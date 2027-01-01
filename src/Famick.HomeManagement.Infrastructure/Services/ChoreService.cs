using Famick.HomeManagement.Core.DTOs.Chores;
using Famick.HomeManagement.Core.Mapping;
using Famick.HomeManagement.Core.Exceptions;
using Famick.HomeManagement.Core.Helpers;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Scheduling;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Infrastructure.Data;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Famick.HomeManagement.Infrastructure.Services;

public class ChoreService : IChoreService
{
    private readonly HomeManagementDbContext _context;
    private readonly ITenantProvider _tenantProvider;
    private readonly IReminderSyncPushService _reminderSyncPush;
    private readonly ILogger<ChoreService> _logger;
    private readonly Dictionary<Guid, TimeZoneInfo> _timeZones = new();

    public ChoreService(
        HomeManagementDbContext context,
        ITenantProvider tenantProvider,
        IReminderSyncPushService reminderSyncPush,
        ILogger<ChoreService> logger)
    {
        _context = context;
        _tenantProvider = tenantProvider;
        _reminderSyncPush = reminderSyncPush;
        _logger = logger;
    }

    // Chore management
    public async Task<ChoreDto> CreateAsync(
        CreateChoreRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Creating chore: {Name}", request.Name);

        // Verify product exists if product consumption is enabled
        if (request.ConsumeProductOnExecution && request.ProductId.HasValue)
        {
            var product = await _context.Products.FindAsync(new object[] { request.ProductId.Value }, cancellationToken);
            if (product == null)
            {
                throw new EntityNotFoundException(nameof(Product), request.ProductId.Value);
            }
        }

        var (assignmentType, assignmentConfig) = NormaliseAssignment(request.AssignmentType, request.AssignmentConfig);
        EnsureAssignmentList(assignmentType, assignmentConfig);
        await EnsureAssignmentUsersAsync(
            assignmentType, assignmentConfig, _context.EffectiveTenantId, [], cancellationToken);

        var chore = ChoreMapper.FromCreateRequest(request);
        chore.Id = Guid.NewGuid();
        (chore.AssignmentType, chore.AssignmentConfig) = (assignmentType, assignmentConfig);
        await AlignStartDateAndDueTimeAsync(chore, _context.EffectiveTenantId, cancellationToken);

        // Set initial assignment based on assignment type
        SetInitialAssignment(chore, assignmentType, assignmentConfig);

        _context.Chores.Add(chore);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Created chore: {Id} - {Name}", chore.Id, chore.Name);
        RefreshReminders(chore.TenantId);

        var choreDto = ChoreMapper.ToDto(chore);
        ApplyNextDue(choreDto, await NextDueAsync(chore, null, cancellationToken));

        return choreDto;
    }

    public async Task<ChoreDto?> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var chore = await _context.Chores
            .Include(c => c.Product)
            .Include(c => c.NextExecutionAssignedToUser)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

        if (chore == null) return null;

        var lastExecution = await GetLastExecutionTimeAsync(id, cancellationToken);
        var choreDto = ChoreMapper.ToDto(chore);
        ApplyNextDue(choreDto, await NextDueAsync(chore, lastExecution, cancellationToken));
        choreDto.ReferencedUsers = await GetReferencedUsersAsync(chore, cancellationToken);

        return choreDto;
    }

    public async Task<List<ChoreSummaryDto>> ListAsync(
        ChoreFilterRequest? filter = null,
        CancellationToken cancellationToken = default)
    {
        var query = _context.Chores
            .Include(c => c.NextExecutionAssignedToUser)
            .AsQueryable();

        // Apply filters
        if (!string.IsNullOrWhiteSpace(filter?.SearchTerm))
        {
            var searchTerm = filter.SearchTerm.ToLower();
            query = query.Where(c =>
                c.Name.ToLower().Contains(searchTerm) ||
                (c.Description != null && c.Description.ToLower().Contains(searchTerm)));
        }

        if (!string.IsNullOrWhiteSpace(filter?.PeriodType))
        {
            query = query.Where(c => c.PeriodType == filter.PeriodType);
        }

        // A shared chore is for each of its members, which are read from its config below.
        if (filter?.AssignedToUserId.HasValue == true)
        {
            query = query.Where(c => c.NextExecutionAssignedToUserId == filter.AssignedToUserId.Value
                || c.AssignmentType == "shared");
        }

        var chores = await query.ToListAsync(cancellationToken);
        if (filter?.AssignedToUserId is { } assignedTo)
        {
            chores = chores
                .Where(c => c.AssignmentType != "shared" || ChoreAssignees.SharedMembers(c).Contains(assignedTo))
                .ToList();
        }

        var summaries = await SummarizeAsync(chores, cancellationToken);
        if (filter?.IsOverdue is { } isOverdue)
        {
            summaries = summaries.Where(s => s.IsOverdue == isOverdue).ToList();
        }

        // Apply sorting
        summaries = (filter?.SortBy?.ToLower()) switch
        {
            "name" => filter.Descending
                ? summaries.OrderByDescending(c => c.Name).ToList()
                : summaries.OrderBy(c => c.Name).ToList(),
            "nextexecutiondate" => filter.Descending
                ? summaries.OrderByDescending(c => c.NextExecutionDate).ToList()
                : summaries.OrderBy(c => c.NextExecutionDate).ToList(),
            _ => summaries.OrderBy(c => c.NextExecutionDate).ToList() // Default sort
        };

        return summaries;
    }

    public async Task<ChoreSummaryDto?> GetSummaryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var chore = await _context.Chores
            .Include(c => c.NextExecutionAssignedToUser)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        return chore == null ? null : (await SummarizeAsync([chore], cancellationToken)).Single();
    }

    /// <summary>The chores with their next due dates, whether they're overdue, and who they're for.</summary>
    private async Task<List<ChoreSummaryDto>> SummarizeAsync(List<Chore> chores, CancellationToken cancellationToken)
    {
        var memberNames = await GetMemberNamesAsync(chores, cancellationToken);

        var summaries = new List<ChoreSummaryDto>();
        foreach (var chore in chores)
        {
            var lastExecution = await GetLastExecutionTimeAsync(chore.Id, cancellationToken);
            var due = await NextDueAsync(chore, lastExecution, cancellationToken);

            var summary = ChoreMapper.ToSummaryDto(chore);
            ApplyMemberNames(summary, chore, memberNames);
            summary.NextExecutionDate = due?.DueAtUtc;
            summary.NextDueDate = due?.DueDate;
            summary.IsOverdue = due?.IsOverdue(DateTime.UtcNow) ?? false;
            summaries.Add(summary);
        }
        return summaries;
    }

    public async Task<ChoreDto> UpdateAsync(
        Guid id,
        UpdateChoreRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Updating chore: {Id}", id);

        var chore = await _context.Chores.FindAsync(new object[] { id }, cancellationToken);
        if (chore == null)
        {
            throw new EntityNotFoundException(nameof(Chore), id);
        }

        // Verify product exists if product consumption is enabled
        if (request.ConsumeProductOnExecution && request.ProductId.HasValue)
        {
            var product = await _context.Products.FindAsync(new object[] { request.ProductId.Value }, cancellationToken);
            if (product == null)
            {
                throw new EntityNotFoundException(nameof(Product), request.ProductId.Value);
            }
        }

        // Who the chore is already assigned to stays valid, so a chore whose rotation names a
        // since-deleted user can still be saved. That's only who its assignment has actually put
        // there, read as it reads them.
        var (assignmentType, assignmentConfig) = NormaliseAssignment(request.AssignmentType, request.AssignmentConfig);
        EnsureAssignmentList(assignmentType, assignmentConfig);
        var previousIds = AssignmentUserIds(chore.AssignmentType, chore.AssignmentConfig);
        if (chore.NextExecutionAssignedToUserId is { } assignee)
            previousIds.Add(assignee);
        await EnsureAssignmentUsersAsync(
            assignmentType, assignmentConfig, chore.TenantId, previousIds, cancellationToken);

        var previousType = chore.AssignmentType;
        // Once per member, as the new rotation is, so dropping a repeat isn't taken for a change
        var previousRotation = ChoreAssignees.ParseUserIds(chore.AssignmentConfig).Distinct().ToList();
        ChoreMapper.Update(request, chore);
        (chore.AssignmentType, chore.AssignmentConfig) = (assignmentType, assignmentConfig);
        await AlignStartDateAndDueTimeAsync(chore, chore.TenantId, cancellationToken);

        // Editing a chore leaves the turn where it is, unless what it's assigned by has changed.
        if (!KeepsAssignee(chore, previousType, previousRotation))
            SetInitialAssignment(chore, assignmentType, assignmentConfig);

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Updated chore: {Id} - {Name}", id, request.Name);
        RefreshReminders(chore.TenantId);

        // Reload and calculate next execution date
        chore = await _context.Chores
            .Include(c => c.Product)
            .Include(c => c.NextExecutionAssignedToUser)
            .FirstAsync(c => c.Id == id, cancellationToken);

        var lastExecution = await GetLastExecutionTimeAsync(id, cancellationToken);
        var choreDto = ChoreMapper.ToDto(chore);
        ApplyNextDue(choreDto, await NextDueAsync(chore, lastExecution, cancellationToken));

        return choreDto;
    }

    public async Task DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Deleting chore: {Id}", id);

        var chore = await _context.Chores.FindAsync(new object[] { id }, cancellationToken);
        if (chore == null)
        {
            throw new EntityNotFoundException(nameof(Chore), id);
        }

        _context.Chores.Remove(chore);
        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Deleted chore: {Id}", id);
        RefreshReminders(chore.TenantId);
    }

    // Execution
    public async Task<ChoreLogDto> ExecuteChoreAsync(
        Guid choreId,
        ExecuteChoreRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Executing chore: {ChoreId}", choreId);

        var chore = await _context.Chores
            .Include(c => c.Product)
            .FirstOrDefaultAsync(c => c.Id == choreId, cancellationToken);

        if (chore == null)
        {
            throw new EntityNotFoundException(nameof(Chore), choreId);
        }

        if (request.DoneByUserId is { } namedDoer)
        {
            await EnsureHouseholdUsersAsync(
                [namedDoer], chore.TenantId, nameof(ExecuteChoreRequest.DoneByUserId),
                "DoneByUserId must be a household member", cancellationToken);
        }

        var trackedTime = request.TrackedTime ?? DateTime.UtcNow;

        // Neither app says who did it, so it's whoever is signed in unless the request names someone.
        var doneByUserId = request.DoneByUserId ?? _tenantProvider.UserId;

        // Create log entry
        var log = new ChoreLog
        {
            Id = Guid.NewGuid(),
            TenantId = chore.TenantId,
            ChoreId = choreId,
            TrackedTime = trackedTime,
            DoneByUserId = doneByUserId,
            Undone = false,
            Skipped = false
        };

        _context.ChoresLog.Add(log);

        // TODO: Future enhancement - consume product if configured (requires StockService)
        // if (chore.ConsumeProductOnExecution && chore.ProductId.HasValue && chore.ProductAmount.HasValue)
        // {
        //     await _stockService.ConsumeAsync(chore.ProductId.Value, chore.ProductAmount.Value, cancellationToken);
        // }

        // Round-robin moves on from whoever did this one, not from the completion before it. A
        // shared chore is done for all of its members, and stays assigned to all of them.
        if (chore.AssignmentType == "round-robin")
        {
            AdvanceRotation(chore, log, doneByUserId);
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Executed chore: {ChoreId}, Log: {LogId}", choreId, log.Id);
        RefreshReminders(chore.TenantId);

        // Reload with navigation properties
        log = await _context.ChoresLog
            .Include(l => l.Chore)
            .Include(l => l.DoneByUser)
            .FirstAsync(l => l.Id == log.Id, cancellationToken);

        return ChoreMapper.ToLogDto(log);
    }

    public async Task UndoExecutionAsync(
        Guid logId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Undoing chore execution: {LogId}", logId);

        var log = await _context.ChoresLog.FindAsync(new object[] { logId }, cancellationToken);
        if (log == null)
        {
            throw new EntityNotFoundException(nameof(ChoreLog), logId);
        }

        if (!log.Undone)
        {
            await RewindRotationAsync(log, cancellationToken);
        }

        log.Undone = true;
        log.UndoneTimestamp = DateTime.UtcNow;

        // TODO: Future enhancement - reverse product consumption if applicable

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Undone chore execution: {LogId}", logId);
        RefreshReminders(log.TenantId);
    }

    public async Task SkipChoreAsync(
        Guid choreId,
        SkipChoreRequest request,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Skipping chore: {ChoreId}", choreId);

        var chore = await _context.Chores.FindAsync(new object[] { choreId }, cancellationToken);
        if (chore == null)
        {
            throw new EntityNotFoundException(nameof(Chore), choreId);
        }

        // A skip handles the occurrence that's due, so the schedule moves on from it as it would
        // from a completion. The server works it out rather than taking one from the request,
        // since it drives the schedule. An overdue occurrence counts as handled now, as a
        // completion would, so the chore moves to its next occurrence after today rather than to
        // one that's also already past.
        var lastExecution = await GetLastExecutionTimeAsync(choreId, cancellationToken);
        DateTime? scheduledExecutionTime = null;
        if (await NextDueAsync(chore, lastExecution, cancellationToken) is { } due)
        {
            var now = DateTime.UtcNow;
            scheduledExecutionTime = due.DueAtUtc > now ? due.DueAtUtc : now;
        }

        var log = new ChoreLog
        {
            Id = Guid.NewGuid(),
            TenantId = chore.TenantId,
            ChoreId = choreId,
            Skipped = true,
            ScheduledExecutionTime = scheduledExecutionTime
        };

        _context.ChoresLog.Add(log);

        // Nobody did a skipped turn, so the rotation moves on from whoever it was assigned to. A
        // shared chore has no turn to move.
        if (chore.AssignmentType == "round-robin")
        {
            AdvanceRotation(chore, log, null);
        }

        await _context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Skipped chore: {ChoreId}", choreId);
        RefreshReminders(chore.TenantId);
    }

    // Scheduling & querying
    public async Task<DateTime?> CalculateNextExecutionDateAsync(
        Guid choreId,
        CancellationToken cancellationToken = default)
    {
        var chore = await _context.Chores.FindAsync(new object[] { choreId }, cancellationToken);
        if (chore == null)
        {
            throw new EntityNotFoundException(nameof(Chore), choreId);
        }

        var lastExecution = await GetLastExecutionTimeAsync(choreId, cancellationToken);
        return (await NextDueAsync(chore, lastExecution, cancellationToken))?.DueAtUtc;
    }

    public async Task<List<ChoreSummaryDto>> GetOverdueChoresAsync(
        CancellationToken cancellationToken = default)
    {
        var allChores = await ListAsync(null, cancellationToken);
        return allChores.Where(c => c.IsOverdue).ToList();
    }

    public async Task<List<ChoreSummaryDto>> GetChoresDueSoonAsync(
        int daysAhead = 7,
        CancellationToken cancellationToken = default)
    {
        var cutoffDate = DateTime.UtcNow.AddDays(daysAhead);
        var allChores = await ListAsync(null, cancellationToken);

        // A chore due today without a time is not overdue until the day ends, but its
        // NextExecutionDate is the start of that day, so "not yet overdue" is the test here
        // rather than "in the future".
        return allChores
            .Where(c => c.NextExecutionDate.HasValue &&
                       c.NextExecutionDate.Value <= cutoffDate &&
                       !c.IsOverdue)
            .ToList();
    }

    // Assignment
    public async Task AssignNextExecutionAsync(
        Guid choreId,
        Guid? userId = null,
        CancellationToken cancellationToken = default)
    {
        var chore = await _context.Chores.FindAsync(new object[] { choreId }, cancellationToken);
        if (chore == null)
        {
            throw new EntityNotFoundException(nameof(Chore), choreId);
        }

        // A shared chore is for all of its members at once, so it has no next assignee to set.
        if (chore.AssignmentType == "shared")
        {
            if (userId.HasValue)
            {
                throw new ValidationException(new[]
                {
                    new ValidationFailure(nameof(userId), "A shared chore has no next assignee")
                });
            }

            chore.NextExecutionAssignedToUserId = null;
            await _context.SaveChangesAsync(cancellationToken);
            return;
        }

        // If userId provided, use it directly
        if (userId.HasValue)
        {
            await EnsureHouseholdUsersAsync(
                [userId.Value], chore.TenantId, nameof(userId), "Assignment ids must be household members",
                cancellationToken);
            chore.NextExecutionAssignedToUserId = userId.Value;
            await _context.SaveChangesAsync(cancellationToken);
            return;
        }

        // If no assignment type, clear assignment
        if (string.IsNullOrEmpty(chore.AssignmentType))
        {
            chore.NextExecutionAssignedToUserId = null;
            await _context.SaveChangesAsync(cancellationToken);
            return;
        }

        // Round-robin assignment
        if (chore.AssignmentType == "round-robin")
        {
            var userIds = ChoreAssignees.ParseUserIds(chore.AssignmentConfig);
            if (userIds.Count == 0)
            {
                chore.NextExecutionAssignedToUserId = null;
                await _context.SaveChangesAsync(cancellationToken);
                return;
            }

            // Get last assigned user from most recent log entry
            var lastLog = await _context.ChoresLog
                .Where(cl => cl.ChoreId == choreId && !cl.Undone && !cl.Skipped)
                .OrderByDescending(cl => cl.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

            chore.NextExecutionAssignedToUserId = NextInRotation(userIds, lastLog?.DoneByUserId);
            await _context.SaveChangesAsync(cancellationToken);
        }
    }

    // History
    public async Task<List<ChoreLogDto>> GetExecutionHistoryAsync(
        Guid choreId,
        int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var query = _context.ChoresLog
            .Include(l => l.Chore)
            .Include(l => l.DoneByUser)
            .Where(l => l.ChoreId == choreId)
            .OrderByDescending(l => l.CreatedAt)
            .AsQueryable();

        if (limit.HasValue)
        {
            query = query.Take(limit.Value);
        }

        var logs = await query.ToListAsync(cancellationToken);

        return logs.Select(ChoreMapper.ToLogDto).ToList();
    }

    // Private helper methods

    /// <summary>
    /// A chore's due date is a reminder devices schedule for themselves, so every change that can
    /// move it tells them to refresh (cloud: silent push; self-hosted: no-op). Not awaited: the
    /// change is saved, and doesn't wait on push delivery.
    /// </summary>
    private void RefreshReminders(Guid tenantId) => _ = _reminderSyncPush.NotifyRemindersChangedAsync(tenantId);

    /// <summary>
    /// The latest occurrence the schedule moves on from, done or skipped. See
    /// <see cref="ChoreSchedule.LastOccurrenceUtc"/>, which this matches in the database.
    /// </summary>
    private async Task<DateTime?> GetLastExecutionTimeAsync(
        Guid choreId,
        CancellationToken cancellationToken)
    {
        return await _context.ChoresLog
            .Where(cl => cl.ChoreId == choreId && !cl.Undone)
            .Select(cl => cl.Skipped ? cl.ScheduledExecutionTime : cl.TrackedTime)
            .MaxAsync(cancellationToken);
    }

    /// <summary>
    /// Hands a round-robin chore to the next person after a completion or a skip: the one after
    /// whoever did it, or after whoever it was assigned to when that isn't someone in the
    /// rotation (a skip, or someone outside it doing it).
    /// </summary>
    /// <remarks>
    /// The entry keeps who had the turn before, so undoing it can put back exactly that.
    /// </remarks>
    private void AdvanceRotation(Chore chore, ChoreLog log, Guid? doneByUserId)
    {
        log.AssignmentChanged = true;
        log.PreviousAssignedToUserId = chore.NextExecutionAssignedToUserId;

        var userIds = ChoreAssignees.ParseUserIds(chore.AssignmentConfig);
        if (userIds.Count == 0)
        {
            chore.NextExecutionAssignedToUserId = null;
            return;
        }

        var from = doneByUserId is { } doer && userIds.Contains(doer)
            ? doer
            : chore.NextExecutionAssignedToUserId;
        chore.NextExecutionAssignedToUserId = NextInRotation(userIds, from);
    }

    /// <summary>
    /// Puts a round-robin chore's turn back to whoever had it before its latest completion or
    /// skip, when that entry is undone, if they're still a user. An older entry
    /// being undone leaves the turn alone, since later turns have moved it on since, and so does
    /// an entry saved before entries recorded who had the turn. A chore that no longer rotates,
    /// such as one now shared, is left as it is.
    /// </summary>
    private async Task RewindRotationAsync(ChoreLog log, CancellationToken cancellationToken)
    {
        if (!log.AssignmentChanged)
            return;

        var chore = await _context.Chores.FindAsync(new object[] { log.ChoreId }, cancellationToken);
        if (chore?.AssignmentType != "round-robin")
            return;

        var latestId = await _context.ChoresLog
            .Where(cl => cl.ChoreId == log.ChoreId && !cl.Undone)
            .OrderByDescending(cl => cl.CreatedAt)
            .Select(cl => cl.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (latestId != log.Id)
            return;

        // The saved person can have been deleted since: restoring them would fail the assignee's
        // foreign key, and the entry could never be undone. Then the turn stays where it is; the
        // undo itself still goes ahead. Someone outside the rotation is put back as they were, since
        // they may have been assigned there on purpose; the next turn moves it on.
        if (log.PreviousAssignedToUserId is { } previous
            && !await _context.Users.AnyAsync(u => u.Id == previous, cancellationToken))
            return;

        chore.NextExecutionAssignedToUserId = log.PreviousAssignedToUserId;
    }

    /// <summary>
    /// The person after <paramref name="from"/> in the rotation, or the first person when
    /// <paramref name="from"/> isn't in it.
    /// </summary>
    private static Guid NextInRotation(List<Guid> userIds, Guid? from)
    {
        if (from is { } current && userIds.Contains(current))
            return userIds[(userIds.IndexOf(current) + 1) % userIds.Count];

        return userIds[0];
    }

    private async Task<ChoreDue?> NextDueAsync(
        Chore chore,
        DateTime? lastExecution,
        CancellationToken cancellationToken)
    {
        var timeZone = await GetTimeZoneAsync(chore.TenantId, cancellationToken);
        return ChoreSchedule.Next(
            ChoreScheduleInput.From(chore), lastExecution, DateTime.UtcNow, timeZone);
    }

    /// <summary>
    /// Fills in the due time from the start date for apps that don't send one yet, and keeps the
    /// start date's time on the due time. See <see cref="ChoreSchedule.AlignStartDateAndDueTime"/>.
    /// A manual chore with a due time and no start date is due today, so it gets today's date
    /// and keeps it until it's done.
    /// </summary>
    private async Task AlignStartDateAndDueTimeAsync(Chore chore, Guid? tenantId, CancellationToken cancellationToken)
    {
        var oneOffWithoutADate = chore.StartDate is null && chore.PeriodType == "manually" && chore.DueTime is not null;
        if (chore.StartDate is null && !oneOffWithoutADate)
            return;

        var timeZone = await GetTimeZoneAsync(tenantId ?? Guid.Empty, cancellationToken);
        if (oneOffWithoutADate)
        {
            var today = HouseholdTimeZone.LocalDate(DateTime.UtcNow, timeZone);
            chore.StartDate = HouseholdTimeZone.ToUtc(today, chore.DueTime!.Value, timeZone);
            return;
        }

        (chore.StartDate, chore.DueTime) =
            ChoreSchedule.AlignStartDateAndDueTime(chore.StartDate, chore.DueTime, timeZone);
    }

    private static void ApplyNextDue(ChoreDto dto, ChoreDue? due)
    {
        dto.NextExecutionDate = due?.DueAtUtc;
        dto.NextDueDate = due?.DueDate;
        dto.IsOverdue = due?.IsOverdue(DateTime.UtcNow) ?? false;
    }

    private async Task<TimeZoneInfo> GetTimeZoneAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (_timeZones.TryGetValue(tenantId, out var cached))
            return cached;

        var timeZoneId = await _context.Tenants
            .Where(t => t.Id == tenantId)
            .Select(t => t.TimeZoneId)
            .FirstOrDefaultAsync(cancellationToken);
        var timeZone = HouseholdTimeZone.Resolve(timeZoneId);
        _timeZones[tenantId] = timeZone;
        return timeZone;
    }

    /// <summary>
    /// The names of the members the shared and round-robin chores among <paramref name="chores"/>
    /// list, deactivated ones included, from each chore's own household, in one query. A user who
    /// has been deleted has no entry.
    /// </summary>
    private async Task<Dictionary<(Guid TenantId, Guid UserId), string>> GetMemberNamesAsync(
        List<Chore> chores, CancellationToken cancellationToken)
    {
        var wanted = chores
            .SelectMany(c => ListedMembers(c).Select(id => (c.TenantId, UserId: id)))
            .ToHashSet();
        if (wanted.Count == 0)
            return new Dictionary<(Guid, Guid), string>();

        var ids = wanted.Select(w => w.UserId).Distinct().ToList();
        var tenantIds = wanted.Select(w => w.TenantId).Distinct().ToList();
        var users = await _context.Users
            .Where(u => ids.Contains(u.Id) && tenantIds.Contains(u.TenantId))
            .Select(u => new { u.Id, u.TenantId, u.FirstName, u.LastName })
            .ToListAsync(cancellationToken);

        return users
            .Where(u => wanted.Contains((u.TenantId, u.Id)))
            .ToDictionary(u => (u.TenantId, u.Id), u => $"{u.FirstName} {u.LastName}".Trim());
    }

    /// <summary>
    /// The members a shared or round-robin chore lists, in its order. Empty for any other chore.
    /// </summary>
    private static List<Guid> ListedMembers(Chore chore) =>
        chore.AssignmentType is "shared" or "round-robin"
            ? ChoreAssignees.ParseUserIds(chore.AssignmentConfig).Distinct().ToList()
            : new List<Guid>();

    /// <summary>
    /// Lists the members a shared or round-robin chore lists, by id and by name, in the order it
    /// lists them. A shared chore has nobody next, so its members' names, joined, also stand in
    /// for the single assignee name that apps without shared chores show.
    /// </summary>
    private static void ApplyMemberNames(
        ChoreSummaryDto summary, Chore chore, Dictionary<(Guid TenantId, Guid UserId), string> memberNames)
    {
        summary.AssignedUserIds = ListedMembers(chore);
        summary.AssignedUserNames = summary.AssignedUserIds
            .Where(id => memberNames.ContainsKey((chore.TenantId, id)))
            .Select(id => memberNames[(chore.TenantId, id)])
            .ToList();
        if (chore.AssignmentType == "shared")
        {
            summary.AssignedToUserName = summary.AssignedUserNames.Count > 0
                ? string.Join(", ", summary.AssignedUserNames)
                : null;
        }
    }

    /// <summary>
    /// The names of the users a chore refers to, from the chore's own household and including
    /// deactivated users, who are left out of the member list but can still be assigned.
    /// </summary>
    private async Task<List<ChoreUserDto>> GetReferencedUsersAsync(Chore chore, CancellationToken cancellationToken)
    {
        var ids = ChoreAssignees.ParseUserIds(chore.AssignmentConfig?.Trim('"'));
        if (chore.NextExecutionAssignedToUserId is { } next)
            ids.Add(next);
        if (ids.Count == 0)
            return new List<ChoreUserDto>();

        var distinct = ids.Distinct().ToList();
        var users = await _context.Users
            .Where(u => u.TenantId == chore.TenantId && distinct.Contains(u.Id))
            .Select(u => new { u.Id, u.FirstName, u.LastName })
            .ToListAsync(cancellationToken);

        return users
            .Select(u => new ChoreUserDto { UserId = u.Id, DisplayName = $"{u.FirstName} {u.LastName}".Trim() })
            .ToList();
    }

    /// <summary>
    /// An assignment as it's saved: one of the known types in its usual spelling, with no config
    /// when there's no type. Any other type is saved as none, which the request validators refuse
    /// before it gets here. A rotation's or a shared chore's list is saved as a JSON array with
    /// each member once, where they first appear, since apps send back lists saved before
    /// members were kept to once. One that lists nobody is unassigned, as picking nobody is in
    /// the apps.
    /// </summary>
    private static (string? Type, string? Config) NormaliseAssignment(string? assignmentType, string? assignmentConfig)
    {
        var type = assignmentType?.Trim().ToLowerInvariant() switch
        {
            "specific-user" => "specific-user",
            "round-robin" => "round-robin",
            "shared" => "shared",
            _ => null
        };
        if (type is "round-robin" or "shared")
        {
            var ids = ChoreAssignees.ParseUserIds(assignmentConfig).Distinct().ToList();
            return ids.Count == 0
                ? (null, null)
                : (type, System.Text.Json.JsonSerializer.Serialize(ids));
        }

        return (type, type is null ? null : assignmentConfig);
    }

    /// <summary>
    /// Refuses a rotation or a shared chore that lists more than
    /// <see cref="ChoreAssignees.MaxListedUsers"/> members, counted once each.
    /// </summary>
    private static void EnsureAssignmentList(string? assignmentType, string? assignmentConfig)
    {
        if (assignmentType is not ("round-robin" or "shared"))
            return;

        if (ChoreAssignees.ParseUserIds(assignmentConfig).Distinct().Count() <= ChoreAssignees.MaxListedUsers)
            return;

        throw new ValidationException(new[]
        {
            new ValidationFailure(nameof(CreateChoreRequest.AssignmentConfig),
                $"An assignment can list at most {ChoreAssignees.MaxListedUsers} members")
        });
    }

    /// <summary>
    /// The users an assignment names, read as <see cref="SetInitialAssignment"/> reads them.
    /// </summary>
    private List<Guid> AssignmentUserIds(string? assignmentType, string? assignmentConfig)
    {
        if (assignmentType == "specific-user" && !string.IsNullOrWhiteSpace(assignmentConfig))
        {
            return Guid.TryParse(assignmentConfig.Trim('"'), out var userId)
                ? new List<Guid> { userId }
                : new List<Guid>();
        }

        return assignmentType is "round-robin" or "shared"
            ? ChoreAssignees.ParseUserIds(assignmentConfig)
            : new List<Guid>();
    }

    /// <summary>
    /// Refuses an assignment that names anyone other than the household's users, active or not.
    /// Users in <paramref name="alreadyAssigned"/> are accepted as they are, since the chore
    /// already names them.
    /// </summary>
    private async Task EnsureAssignmentUsersAsync(
        string? assignmentType,
        string? assignmentConfig,
        Guid? tenantId,
        ICollection<Guid> alreadyAssigned,
        CancellationToken cancellationToken)
    {
        var ids = AssignmentUserIds(assignmentType, assignmentConfig)
            .Where(id => !alreadyAssigned.Contains(id));
        await EnsureHouseholdUsersAsync(
            ids, tenantId, nameof(CreateChoreRequest.AssignmentConfig), "Assignment ids must be household members",
            cancellationToken);
    }

    /// <summary>
    /// Refuses <paramref name="userIds"/> unless each is one of the household's users, active or not.
    /// </summary>
    private async Task EnsureHouseholdUsersAsync(
        IEnumerable<Guid> userIds,
        Guid? tenantId,
        string propertyName,
        string message,
        CancellationToken cancellationToken)
    {
        var ids = userIds.Distinct().ToList();
        if (ids.Count == 0)
            return;

        var known = await _context.Users
            .Where(u => u.TenantId == tenantId && ids.Contains(u.Id))
            .CountAsync(cancellationToken);
        if (known == ids.Count)
            return;

        throw new ValidationException(new[] { new ValidationFailure(propertyName, message) });
    }

    /// <summary>
    /// Whether an edit leaves a round-robin chore's turn with whoever has it: the rotation is
    /// unchanged, or it changed and they're still in it. Changing the assignment type, or a
    /// rotation that no longer includes them, starts it again from its first person.
    /// </summary>
    private bool KeepsAssignee(Chore chore, string? previousType, List<Guid> previousRotation)
    {
        if (chore.AssignmentType != "round-robin" || previousType != chore.AssignmentType)
            return false;
        if (chore.NextExecutionAssignedToUserId is not { } current)
            return false;

        var rotation = ChoreAssignees.ParseUserIds(chore.AssignmentConfig);
        return rotation.SequenceEqual(previousRotation) || rotation.Contains(current);
    }

    private void SetInitialAssignment(Chore chore, string? assignmentType, string? assignmentConfig)
    {
        // A shared chore is assigned to all of its members, so nobody is next.
        if (string.IsNullOrEmpty(assignmentType) || assignmentType == "shared")
        {
            chore.NextExecutionAssignedToUserId = null;
            return;
        }

        if (assignmentType == "specific-user" && !string.IsNullOrWhiteSpace(assignmentConfig))
        {
            // For specific-user, the config is the user ID
            if (Guid.TryParse(assignmentConfig.Trim('"'), out var userId))
            {
                chore.NextExecutionAssignedToUserId = userId;
            }
        }
        else if (assignmentType == "round-robin")
        {
            // For round-robin, assign to the first user in the list initially
            var userIds = ChoreAssignees.ParseUserIds(assignmentConfig);
            chore.NextExecutionAssignedToUserId = userIds.FirstOrDefault();
            if (chore.NextExecutionAssignedToUserId == Guid.Empty)
            {
                chore.NextExecutionAssignedToUserId = null;
            }
        }
    }
}
