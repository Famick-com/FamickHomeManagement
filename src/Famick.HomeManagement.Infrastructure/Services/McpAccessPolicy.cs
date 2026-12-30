using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Core.Subscription;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Famick.HomeManagement.Infrastructure.Services;

public class McpAccessPolicy : IMcpAccessPolicy
{
    private static readonly McpAccess NotAllowed = new(McpAccessStatus.NotAllowed, CanWrite: false);
    private static readonly McpAccess MemberMustAct = new(McpAccessStatus.MemberMustAct, CanWrite: false);
    private static readonly McpAccess PlanNotIncluded = new(McpAccessStatus.PlanNotIncluded, CanWrite: false);

    private readonly HomeManagementDbContext _context;
    private readonly IMultiTenancyOptions _multiTenancy;
    private readonly IConfiguration _configuration;
    private readonly TimeProvider _timeProvider;

    public McpAccessPolicy(
        HomeManagementDbContext context,
        IMultiTenancyOptions multiTenancy,
        IConfiguration configuration,
        TimeProvider? timeProvider = null)
    {
        _context = context;
        _multiTenancy = multiTenancy;
        _configuration = configuration;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<McpAccess> CheckAsync(
        Guid userId, Guid tenantId, bool writeGranted, CancellationToken cancellationToken = default)
    {
        // Filters are ignored because the credential is what says which household this is, so no
        // tenant is known yet. Both ids are matched explicitly instead. A pending deletion is
        // checked here because the app's own check goes by when a sign-in was issued, which a
        // long-lived credential doesn't have; using one must not call the deletion off either.
        var user = await _context.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId
                && u.IsActive && u.DeletionRequestedAt == null, cancellationToken);
        if (user is null)
        {
            return NotAllowed;
        }

        var roles = await _context.UserRoles
            .IgnoreQueryFilters()
            .Where(r => r.UserId == userId && r.TenantId == tenantId)
            .Select(r => r.Role)
            .ToListAsync(cancellationToken);
        if (roles.Count == 0)
        {
            return NotAllowed;
        }

        var tenant = await _context.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(t => t.Id == tenantId && t.IsActive && t.DeletionRequestedAt == null)
            .Select(t => new { t.SubscriptionTier, t.SubscriptionExpiresAt, t.TrialEndsAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (tenant is null)
        {
            return NotAllowed;
        }

        if (user.MustChangePassword || LoginResponseHelper.MustAcceptTerms(user, _multiTenancy, _configuration))
        {
            return MemberMustAct;
        }

        // Self-hosted households have no plan. In the cloud, assistants need a plan that is both
        // Home and current: the app lets a lapsed household go on reading, an assistant doesn't.
        if (_multiTenancy.IsMultiTenantEnabled)
        {
            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var trialActive = tenant.TrialEndsAt > now;
            if (SubscriptionFeatureMap.GetEffectiveTier(tenant.SubscriptionTier, trialActive) < SubscriptionTier.Home
                || !SubscriptionFeatureMap.CanWrite(tenant.SubscriptionTier, trialActive, tenant.SubscriptionExpiresAt, now))
            {
                return PlanNotIncluded;
            }
        }

        return new McpAccess(
            McpAccessStatus.Allowed,
            writeGranted && roles.Any(r => r is Role.Editor or Role.Admin));
    }
}
