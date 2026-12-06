using System.Net;
using System.Runtime.CompilerServices;
using Famick.HomeManagement.Core.DTOs.Devices;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Messaging.DTOs;
using Famick.HomeManagement.Messaging.Interfaces;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Famick.HomeManagement.Shared.Tests.Integration.Services;

/// <summary>
/// The device-code flow against a real database: a device starts, a member approves, the device
/// polls its credential out once, and the credential works until the device is revoked.
/// </summary>
public class HouseholdDevicePostgresTests : IClassFixture<PostgresContainerFixture>
{
    private const string VerificationUri = "https://home.example/link";
    private const string BaseUrl = "https://home.example";

    private readonly PostgresContainerFixture _fixture;
    private readonly ManualClock _clock = new();
    private readonly MemoryDeviceAuthorizationStore _store;

    public HouseholdDevicePostgresTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
        _store = new MemoryDeviceAuthorizationStore(_clock);
    }

    [Fact]
    public async Task An_approved_device_polls_out_a_credential_that_signs_it_in_to_the_household()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        await using var db = ContextFor(null);
        var devices = Service(db);

        var codes = await devices.StartAsync("Living Room", VerificationUri);
        codes.UserCode.Should().MatchRegex("^[BCDFGHJKLMNPQRSTVWXZ]{4}-[BCDFGHJKLMNPQRSTVWXZ]{4}$");
        codes.VerificationUriComplete.Should().Be($"{VerificationUri}?code={codes.UserCode}");
        codes.Interval.Should().Be(5);
        codes.ExpiresIn.Should().Be(600);

        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.AuthorizationPending);

        var pending = await devices.GetPendingAsync(codes.UserCode.ToLowerInvariant().Replace("-", " "));
        pending!.DeviceName.Should().Be("Living Room");

        (await devices.ApproveAsync(codes.UserCode, tenantId, userId, "Den TV", BaseUrl)).Should().Be(DeviceApprovalResult.Approved);
        _clock.Advance(TimeSpan.FromSeconds(5));
        var issued = await devices.RedeemAsync(codes.DeviceCode);

        issued.Token!.AccessToken.Should().StartWith(HouseholdDeviceService.CredentialPrefix);
        issued.Token.DeviceName.Should().Be("Den TV");
        var signedIn = await devices.AuthenticateAsync(issued.Token.AccessToken);
        signedIn.Should().Be(new AuthenticatedHouseholdDevice(issued.Token.DeviceId, tenantId, "Den TV"));

        var stored = await db.HouseholdDevices.AsNoTracking().SingleAsync(d => d.Id == issued.Token.DeviceId);
        stored.TenantId.Should().Be(tenantId);
        stored.ApprovedByUserId.Should().Be(userId);
        stored.TokenHash.Should().NotContain(issued.Token.AccessToken, "only the credential's hash is kept");
    }

    [Fact]
    public async Task An_approval_is_redeemed_once_even_when_the_device_polls_twice_at_once()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var codes = await Service(ContextFor(null)).StartAsync("TV", VerificationUri);
        await Service(ContextFor(null)).ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl);

        // Both polls read the approval before either acts on it: the interleaving where only the
        // store's compare-and-swap stands between the household and two credentials.
        var bothRead = new BothReadStore(_store);
        await using var first = ContextFor(null);
        await using var second = ContextFor(null);
        var results = await Task.WhenAll(
            Service(first, bothRead).RedeemAsync(codes.DeviceCode),
            Service(second, bothRead).RedeemAsync(codes.DeviceCode));

        results.Count(r => r.Token is not null).Should().Be(1);
        results.Single(r => r.Token is null).Error.Should().Be(DeviceTokenError.ExpiredToken);
        await using var db = ContextFor(null);
        (await db.HouseholdDevices.CountAsync(d => d.TenantId == tenantId)).Should().Be(1);
    }

    [Fact]
    public async Task A_member_can_still_approve_however_often_the_device_polls_between_reading_and_answering()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var codes = await Service(ContextFor(null)).StartAsync("TV", VerificationUri);
        var pollsBetween = new PollsAfterReadsStore(_store, times: 20, () => Service(ContextFor(null)).RedeemAsync(codes.DeviceCode));

        (await Service(ContextFor(null), pollsBetween).ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl)).Should().Be(DeviceApprovalResult.Approved);

        pollsBetween.Polls.Should().Be(20);
        _clock.Advance(TimeSpan.FromSeconds(5));
        (await Service(ContextFor(null)).RedeemAsync(codes.DeviceCode)).Token.Should().NotBeNull();
    }

    [Fact]
    public async Task An_approval_survives_a_failed_save_and_the_next_poll_gets_the_credential()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var codes = await Service(ContextFor(null)).StartAsync("TV", VerificationUri);
        await Service(ContextFor(null)).ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl);

        var broken = ContextFor(null);
        await broken.DisposeAsync();
        var failed = () => Service(broken).RedeemAsync(codes.DeviceCode);
        await failed.Should().ThrowAsync<ObjectDisposedException>();

        (await Service(ContextFor(null)).RedeemAsync(codes.DeviceCode)).Token.Should().NotBeNull();
        await using var db = ContextFor(null);
        (await db.HouseholdDevices.CountAsync(d => d.TenantId == tenantId)).Should().Be(1);
    }

    [Fact]
    public async Task Polling_faster_than_the_interval_is_told_to_slow_down_by_five_more_seconds()
    {
        var devices = Service(ContextFor(null));
        var codes = await devices.StartAsync("TV", VerificationUri);

        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.AuthorizationPending);
        _clock.Advance(TimeSpan.FromSeconds(2));
        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.SlowDown);

        // The interval is now ten seconds: six is still too soon, ten is not.
        _clock.Advance(TimeSpan.FromSeconds(6));
        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.SlowDown);
        _clock.Advance(TimeSpan.FromSeconds(15));
        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.AuthorizationPending);
    }

    [Fact]
    public async Task A_refused_device_is_told_so_once_and_its_code_cannot_then_be_approved()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var devices = Service(ContextFor(null));
        var codes = await devices.StartAsync("TV", VerificationUri);

        (await devices.DenyAsync(codes.UserCode)).Should().BeTrue();
        (await devices.ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl)).Should().Be(DeviceApprovalResult.NotWaiting);

        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.AccessDenied);
        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.ExpiredToken);
    }

    [Fact]
    public async Task Codes_stop_working_after_ten_minutes()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var devices = Service(ContextFor(null));
        var codes = await devices.StartAsync("TV", VerificationUri);

        _clock.Advance(TimeSpan.FromMinutes(10));

        (await devices.GetPendingAsync(codes.UserCode)).Should().BeNull();
        (await devices.ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl)).Should().Be(DeviceApprovalResult.NotWaiting);
        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.ExpiredToken);
    }

    [Fact]
    public async Task A_revoked_device_is_refused_on_its_next_request()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var credential = await SignInDeviceAsync(tenantId, userId);
        var device = await Service(ContextFor(null)).AuthenticateAsync(credential);

        await using (var db = ContextFor(tenantId))
        {
            (await Service(db).RevokeAsync(device!.Id)).Should().BeTrue();
        }

        (await Service(ContextFor(null)).AuthenticateAsync(credential)).Should().BeNull();
    }

    [Fact]
    public async Task A_device_is_refused_while_its_household_is_inactive()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var credential = await SignInDeviceAsync(tenantId, userId);

        await using (var db = ContextFor(null))
        {
            await db.Tenants.Where(t => t.Id == tenantId).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false));
        }

        (await Service(ContextFor(null)).AuthenticateAsync(credential)).Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("fhd_")]
    [InlineData("fhd_not-a-credential")]
    [InlineData("fhd_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("fhd_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA!")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.e30.sig")]
    public async Task Anything_but_an_issued_credential_signs_nobody_in(string credential)
    {
        (await Service(ContextFor(null)).AuthenticateAsync(credential)).Should().BeNull();
    }

    [Fact]
    public async Task Last_used_is_recorded_without_writing_on_every_request()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var credential = await SignInDeviceAsync(tenantId, userId);
        var start = _clock.GetUtcNow().UtcDateTime;

        await Service(ContextFor(null)).AuthenticateAsync(credential);
        _clock.Advance(TimeSpan.FromMinutes(4));
        await Service(ContextFor(null)).AuthenticateAsync(credential);
        (await LastUsedAsync(tenantId)).Should().BeCloseTo(start, TimeSpan.FromMilliseconds(1));

        _clock.Advance(TimeSpan.FromMinutes(1));
        await Service(ContextFor(null)).AuthenticateAsync(credential);
        (await LastUsedAsync(tenantId)).Should().BeCloseTo(start.AddMinutes(5), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task A_household_lists_renames_and_revokes_only_its_own_devices()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var (otherTenantId, otherUserId) = await SeedHouseholdAsync();
        await SignInDeviceAsync(tenantId, userId, "Kitchen");
        await SignInDeviceAsync(otherTenantId, otherUserId, "Theirs");

        await using var db = ContextFor(tenantId);
        var devices = Service(db);
        var listed = await devices.ListAsync();

        listed.Should().ContainSingle();
        listed[0].Name.Should().Be("Kitchen");
        listed[0].ApprovedBy.Should().Be("Pat Member");

        await using var other = ContextFor(null);
        var theirs = await other.HouseholdDevices.AsNoTracking().SingleAsync(d => d.TenantId == otherTenantId);
        (await devices.RenameAsync(theirs.Id, "Mine now")).Should().BeNull();
        (await devices.RevokeAsync(theirs.Id)).Should().BeFalse();

        (await devices.RenameAsync(listed[0].Id, "  Kitchen\u0007 TV  "))!.Name.Should().Be("Kitchen TV");
        var nothingLeft = () => devices.RenameAsync(listed[0].Id, "\u0007 ");
        await nothingLeft.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("deactivated")]
    [InlineData("now a viewer")]
    [InlineData("leaving")]
    [InlineData("household leaving")]
    public async Task A_device_stops_working_once_its_approver_could_no_longer_approve_it(string change)
    {
        // The paths that end a member's standing also remove their devices; this is the check
        // that holds even when one of them doesn't.
        var (tenantId, userId) = await SeedHouseholdAsync();
        var credential = await SignInDeviceAsync(tenantId, userId);

        await using (var db = ContextFor(null))
        {
            var users = db.Users.IgnoreQueryFilters().Where(u => u.Id == userId);
            _ = change switch
            {
                "deleted" => await users.ExecuteDeleteAsync(),
                "deactivated" => await users.ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false)),
                "now a viewer" => await db.UserRoles.IgnoreQueryFilters().Where(r => r.UserId == userId)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Role, Role.Viewer)),
                "leaving" => await users.ExecuteUpdateAsync(s => s.SetProperty(u => u.DeletionRequestedAt, DateTime.UtcNow)),
                _ => await db.Tenants.Where(t => t.Id == tenantId)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.DeletionRequestedAt, DateTime.UtcNow)),
            };
        }

        (await Service(ContextFor(null)).AuthenticateAsync(credential)).Should().BeNull();
    }

    [Fact]
    public async Task A_device_approved_by_an_admin_works()
    {
        var (tenantId, userId) = await SeedHouseholdAsync(Role.Admin);

        (await Service(ContextFor(null)).AuthenticateAsync(await SignInDeviceAsync(tenantId, userId))).Should().NotBeNull();
    }

    [Fact]
    public async Task Removing_a_members_devices_leaves_everyone_elses()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var otherId = await AddMemberAsync(tenantId);
        var theirs = await SignInDeviceAsync(tenantId, userId, "Theirs");
        var others = await SignInDeviceAsync(tenantId, otherId, "Other's");

        await using (var db = ContextFor(null))
        {
            await HouseholdDeviceService.RemoveAllApprovedByAsync(db, userId, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        (await Service(ContextFor(null)).AuthenticateAsync(theirs)).Should().BeNull();
        (await Service(ContextFor(null)).AuthenticateAsync(others)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_sweep_finishes_when_a_device_it_read_is_withdrawn_before_it_saves()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var withdrawn = await SignInDeviceAsync(tenantId, userId, "Withdrawn");
        var swept = await SignInDeviceAsync(tenantId, userId, "Swept");
        var withdrawnId = (await Service(ContextFor(null)).AuthenticateAsync(withdrawn))!.Id;

        await using (var db = ContextFor(null, new WithdrawOnFirstSave(() => ContextFor(null), withdrawnId)))
        {
            await HouseholdDeviceService.SweepAllApprovedByAsync(db, userId, CancellationToken.None);
        }

        (await Service(ContextFor(null)).AuthenticateAsync(swept)).Should().BeNull();
        await using var after = ContextFor(null);
        (await after.HouseholdDevices.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenantId)).Should().BeFalse();
    }

    [Fact]
    public async Task An_approval_made_before_the_approvers_sessions_ended_is_refused_when_redeemed()
    {
        // The member approves, then their password is reset (which removes their devices, but
        // this one does not exist yet), then the device polls.
        var (tenantId, userId) = await SeedHouseholdAsync();
        var devices = Service(ContextFor(null));
        var codes = await devices.StartAsync("TV", VerificationUri);
        await devices.ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl);
        await EndSessionsAsync(tenantId, userId, _clock.GetUtcNow().AddSeconds(1));

        _clock.Advance(TimeSpan.FromSeconds(5));
        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.AccessDenied);

        await using var db = ContextFor(null);
        (await db.HouseholdDevices.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenantId)).Should().BeFalse();
        (await devices.RedeemAsync(codes.DeviceCode)).Error.Should().Be(DeviceTokenError.ExpiredToken, "the approval is spent");
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]
    public async Task An_approval_in_the_same_second_as_the_sessions_ending_is_refused(int secondsFromApproval, bool refused)
    {
        // A password change writes the current second, so an approval in that second could be
        // from either side of it
        var (tenantId, userId) = await SeedHouseholdAsync();
        var devices = Service(ContextFor(null));
        var codes = await devices.StartAsync("TV", VerificationUri);
        await devices.ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl);
        await EndSessionsAsync(tenantId, userId, _clock.GetUtcNow().AddSeconds(secondsFromApproval));

        _clock.Advance(TimeSpan.FromSeconds(5));
        var redeemed = await devices.RedeemAsync(codes.DeviceCode);

        (redeemed.Error == DeviceTokenError.AccessDenied).Should().Be(refused);
    }

    [Fact]
    public async Task Approvals_past_the_cap_wait_at_redemption_until_a_device_is_removed()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        await AddDevicesAsync(tenantId, HouseholdDeviceService.MaxDevicesPerHousehold - 1);
        var devices = Service(ContextFor(null));
        var first = await devices.StartAsync("First", VerificationUri);
        var second = await devices.StartAsync("Second", VerificationUri);
        await devices.ApproveAsync(first.UserCode, tenantId, userId, null, BaseUrl);
        await devices.ApproveAsync(second.UserCode, tenantId, userId, null, BaseUrl);
        _clock.Advance(TimeSpan.FromSeconds(5));

        (await devices.RedeemAsync(first.DeviceCode)).Token.Should().NotBeNull();
        (await devices.RedeemAsync(second.DeviceCode)).Error.Should().Be(DeviceTokenError.AuthorizationPending);

        await using (var db = ContextFor(null))
        {
            await db.HouseholdDevices.Where(d => d.TenantId == tenantId && d.Name.StartsWith("TV ")).Take(1).ExecuteDeleteAsync();
        }
        (await Service(ContextFor(null)).RedeemAsync(second.DeviceCode)).Token.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_after_the_device_is_saved_withdraws_it_and_keeps_the_approval(bool cancelled)
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        Exception failure = cancelled ? new OperationCanceledException() : new InvalidOperationException("store unavailable");
        var failing = new FailingRemoveStore(_store, failure);
        var devices = Service(ContextFor(null), failing);
        var codes = await devices.StartAsync("TV", VerificationUri);
        await devices.ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl);
        _clock.Advance(TimeSpan.FromSeconds(5));

        var act = () => devices.RedeemAsync(codes.DeviceCode);
        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        await using (var db = ContextFor(null))
        {
            (await db.HouseholdDevices.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenantId)).Should().BeFalse();
        }

        (await Service(ContextFor(null), failing).RedeemAsync(codes.DeviceCode)).Token.Should().NotBeNull();
        await using var after = ContextFor(null);
        (await after.HouseholdDevices.IgnoreQueryFilters().CountAsync(d => d.TenantId == tenantId)).Should().Be(1);
    }

    [Fact]
    public async Task One_admin_failing_to_get_the_email_does_not_stop_the_rest()
    {
        var (tenantId, editorId) = await SeedHouseholdAsync();
        var firstAdmin = await AddMemberAsync(tenantId, Role.Admin);
        var secondAdmin = await AddMemberAsync(tenantId, Role.Admin);
        var messages = new Mock<IMessageService>();
        messages.Setup(m => m.SendTransactionalAsync(It.IsAny<string>(), It.IsAny<MessageType>(), It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("mailbox unavailable"));
        var devices = Service(ContextFor(null), services: Services(messages.Object));
        var codes = await devices.StartAsync("TV", VerificationUri);

        await devices.ApproveAsync(codes.UserCode, tenantId, editorId, null, BaseUrl);

        foreach (var admin in new[] { firstAdmin, secondAdmin })
            messages.Verify(m => m.SendTransactionalAsync(
                $"member-{admin:N}@example.com", MessageType.HouseholdDeviceApproved, It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()),
                Times.Once);
    }

    [Fact]
    public async Task Two_approvals_redeeming_at_once_into_the_last_place_do_not_pass_the_cap()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        await AddDevicesAsync(tenantId, HouseholdDeviceService.MaxDevicesPerHousehold - 1);
        var devices = Service(ContextFor(null));
        var first = await devices.StartAsync("First", VerificationUri);
        var second = await devices.StartAsync("Second", VerificationUri);
        await devices.ApproveAsync(first.UserCode, tenantId, userId, null, BaseUrl);
        await devices.ApproveAsync(second.UserCode, tenantId, userId, null, BaseUrl);
        _clock.Advance(TimeSpan.FromSeconds(5));

        // Both have counted 19 before either saves
        var bothCounted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = new StrongBox<int>();
        var results = await Task.WhenAll(
            Service(ContextFor(null, new SaveTogether(bothCounted, arrivals))).RedeemAsync(first.DeviceCode),
            Service(ContextFor(null, new SaveTogether(bothCounted, arrivals))).RedeemAsync(second.DeviceCode));

        results.Count(r => r.Token is not null).Should().BeLessThanOrEqualTo(1);
        await using (var db = ContextFor(null))
        {
            (await db.HouseholdDevices.IgnoreQueryFilters().CountAsync(d => d.TenantId == tenantId))
                .Should().BeLessThanOrEqualTo(HouseholdDeviceService.MaxDevicesPerHousehold);
        }

        _clock.Advance(TimeSpan.FromSeconds(5));
        var again = new[]
        {
            await Service(ContextFor(null)).RedeemAsync(first.DeviceCode),
            await Service(ContextFor(null)).RedeemAsync(second.DeviceCode)
        };
        (results.Concat(again).Count(r => r.Token is not null)).Should().Be(1, "the last place goes to one of them");
        await using var after = ContextFor(null);
        (await after.HouseholdDevices.IgnoreQueryFilters().CountAsync(d => d.TenantId == tenantId))
            .Should().Be(HouseholdDeviceService.MaxDevicesPerHousehold);
    }

    private async Task AddDevicesAsync(Guid tenantId, int count)
    {
        await using var db = ContextFor(null);
        db.HouseholdDevices.AddRange(Enumerable.Range(0, count).Select(i =>
            new HouseholdDevice { Id = Guid.NewGuid(), TenantId = tenantId, Name = $"TV {i}", TokenHash = Guid.NewGuid().ToString("N") }));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_approval_made_after_the_approvers_sessions_ended_is_redeemed()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        await EndSessionsAsync(tenantId, userId, _clock.GetUtcNow().AddMinutes(-1));

        (await Service(ContextFor(null)).AuthenticateAsync(await SignInDeviceAsync(tenantId, userId))).Should().NotBeNull();
    }

    private async Task EndSessionsAsync(Guid tenantId, Guid userId, DateTimeOffset at)
    {
        await using var db = ContextFor(null);
        db.UserJwtMinIats.Add(new UserJwtMinIat
        {
            Id = Guid.NewGuid(), TenantId = tenantId, UserId = userId, MinIat = at.ToUnixTimeSeconds()
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_full_household_is_refused_and_the_code_waits_until_a_device_is_removed()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        await using (var db = ContextFor(null))
        {
            db.HouseholdDevices.AddRange(Enumerable.Range(0, HouseholdDeviceService.MaxDevicesPerHousehold).Select(i =>
                new HouseholdDevice { Id = Guid.NewGuid(), TenantId = tenantId, Name = $"TV {i}", TokenHash = Guid.NewGuid().ToString("N") }));
            await db.SaveChangesAsync();
        }
        var devices = Service(ContextFor(null));
        var codes = await devices.StartAsync("One more", VerificationUri);

        (await devices.ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl)).Should().Be(DeviceApprovalResult.HouseholdFull);
        (await devices.GetPendingAsync(codes.UserCode)).Should().NotBeNull("the code is left for after a device is removed");
        (await devices.ApproveAsync("BCDF-GHJK", tenantId, userId, null, BaseUrl))
            .Should().Be(DeviceApprovalResult.NotWaiting, "removing a device would not bring back a code that isn't waiting");

        await using (var db = ContextFor(null))
        {
            await db.HouseholdDevices.Where(d => d.TenantId == tenantId).Take(1).ExecuteDeleteAsync();
        }
        (await Service(ContextFor(null)).ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl)).Should().Be(DeviceApprovalResult.Approved);
    }

    [Fact]
    public async Task A_name_loses_invisible_formatting_and_anything_past_its_length()
    {
        var devices = Service(ContextFor(null));

        // U+202E reverses what follows; U+200B is a zero-width space
        var codes = await devices.StartAsync("\u202EVT\u200B moor gniviL", VerificationUri);
        (await devices.GetPendingAsync(codes.UserCode))!.DeviceName.Should().Be("VT moor gniviL");

        // U+E0001 is formatting outside the BMP, written as two UTF-16 halves; the TV emoji is not
        var tagOnly = await devices.StartAsync("\U000E0001", VerificationUri);
        (await devices.GetPendingAsync(tagOnly.UserCode))!.DeviceName.Should().Be("Household device");
        var emoji = await devices.StartAsync("\U0001F4FA Den\U000E0001", VerificationUri);
        (await devices.GetPendingAsync(emoji.UserCode))!.DeviceName.Should().Be("\U0001F4FA Den");

        // Cut short before filtering, at a length that falls between U+E0001's two halves
        var cutInTwo = await devices.StartAsync(new string('\u200B', 399) + "\U000E0001", VerificationUri);
        (await devices.GetPendingAsync(cutInTwo.UserCode))!.DeviceName.Should().Be("Household device");

        var longName = await devices.StartAsync(new string('x', 100_000), VerificationUri);
        (await devices.GetPendingAsync(longName.UserCode))!.DeviceName.Should().HaveLength(100);
    }

    [Fact]
    public async Task A_device_unused_for_ninety_days_stops_working_and_is_listed_as_expired()
    {
        var (tenantId, userId) = await SeedHouseholdAsync();
        var credential = await SignInDeviceAsync(tenantId, userId);
        await Service(ContextFor(null)).AuthenticateAsync(credential);

        _clock.Advance(TimeSpan.FromDays(89));
        (await Service(ContextFor(null)).AuthenticateAsync(credential)).Should().NotBeNull("using it keeps it alive");

        _clock.Advance(TimeSpan.FromDays(91));
        (await Service(ContextFor(null)).AuthenticateAsync(credential)).Should().BeNull();
        await using var scoped = ContextFor(tenantId);
        (await Service(scoped).ListAsync()).Single().IsExpired.Should().BeTrue();
    }

    [Fact]
    public async Task Every_admin_is_told_when_a_device_is_approved()
    {
        var (tenantId, editorId) = await SeedHouseholdAsync();
        var adminId = await AddMemberAsync(tenantId, Role.Admin);
        await AddMemberAsync(tenantId, Role.Viewer);
        var messages = new Mock<IMessageService>();
        var devices = Service(ContextFor(null), services: Services(messages.Object));
        var codes = await devices.StartAsync("Living Room", VerificationUri);

        (await devices.ApproveAsync(codes.UserCode, tenantId, editorId, "Den TV", BaseUrl)).Should().Be(DeviceApprovalResult.Approved);

        messages.Verify(m => m.SendTransactionalAsync(
            $"member-{adminId:N}@example.com",
            MessageType.HouseholdDeviceApproved,
            It.Is<HouseholdDeviceApprovedData>(d => d.DeviceName == "Den TV" && d.ApprovedByName == "Pat Member"
                && d.HouseholdName == "Household" && d.DevicesLink == "https://home.example/settings/devices"),
            It.IsAny<CancellationToken>()), Times.Once);
        messages.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_approval_stands_when_the_email_cannot_be_sent()
    {
        var (tenantId, adminId) = await SeedHouseholdAsync(Role.Admin);
        var messages = new Mock<IMessageService>();
        messages.Setup(m => m.SendTransactionalAsync(It.IsAny<string>(), It.IsAny<MessageType>(), It.IsAny<IMessageData>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("mail provider down"));
        var devices = Service(ContextFor(null), services: Services(messages.Object));
        var codes = await devices.StartAsync("Living Room", VerificationUri);

        (await devices.ApproveAsync(codes.UserCode, tenantId, adminId, null, BaseUrl)).Should().Be(DeviceApprovalResult.Approved);
        _clock.Advance(TimeSpan.FromSeconds(5));
        (await devices.RedeemAsync(codes.DeviceCode)).Token.Should().NotBeNull();
    }

    [Theory]
    [InlineData("203.0.113.5", "203.0.113.5", true)]
    [InlineData("203.0.113.5", "198.51.100.7", false)]
    [InlineData("192.168.1.20", "192.168.1.31", true)]
    [InlineData("2001:db8:1:2::10", "2001:db8:1:2::99", true)]
    [InlineData("2001:db8:1:2::10", "2001:db8:1:3::10", false)]
    [InlineData("203.0.113.5", null, null)]
    public async Task The_member_is_told_whether_the_device_started_from_their_network(string requestedFrom, string? askedFrom, bool? same)
    {
        var devices = Service(ContextFor(null));
        var codes = await devices.StartAsync("Living Room", VerificationUri, IPAddress.Parse(requestedFrom));

        var pending = await devices.GetPendingAsync(codes.UserCode, askedFrom is null ? null : IPAddress.Parse(askedFrom));

        pending!.SameNetwork.Should().Be(same);
        pending.RequestedAt.Should().Be(_clock.GetUtcNow().UtcDateTime);
    }

    private static IServiceProvider Services(IMessageService messages) =>
        Mock.Of<IServiceProvider>(p => p.GetService(typeof(IMessageService)) == messages);

    private async Task<string> SignInDeviceAsync(Guid tenantId, Guid userId, string name = "TV")
    {
        var devices = Service(ContextFor(null));
        var codes = await devices.StartAsync(name, VerificationUri);
        await devices.ApproveAsync(codes.UserCode, tenantId, userId, null, BaseUrl);
        return (await devices.RedeemAsync(codes.DeviceCode)).Token!.AccessToken;
    }

    private async Task<DateTime?> LastUsedAsync(Guid tenantId)
    {
        await using var db = ContextFor(null);
        return await db.HouseholdDevices.Where(d => d.TenantId == tenantId).Select(d => d.LastUsedAt).SingleAsync();
    }

    private async Task<(Guid TenantId, Guid UserId)> SeedHouseholdAsync(Role role = Role.Editor)
    {
        var tenantId = Guid.NewGuid();
        await using (var db = ContextFor(null))
        {
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Household" });
            await db.SaveChangesAsync();
        }
        return (tenantId, await AddMemberAsync(tenantId, role));
    }

    /// <summary>A member who can approve a device unless <paramref name="role"/> says otherwise.</summary>
    private async Task<Guid> AddMemberAsync(Guid tenantId, Role role = Role.Editor)
    {
        var userId = Guid.NewGuid();
        await using var db = ContextFor(null);
        db.UserRoles.Add(new UserRole { Id = Guid.NewGuid(), TenantId = tenantId, UserId = userId, Role = role });
        db.Users.Add(new User
        {
            Id = userId,
            TenantId = tenantId,
            Username = $"member-{userId:N}",
            Email = $"member-{userId:N}@example.com",
            FirstName = "Pat",
            LastName = "Member",
            PasswordHash = "unused",
            IsActive = true
        });
        await db.SaveChangesAsync();
        return userId;
    }

    private HouseholdDeviceService Service(
        HomeManagementDbContext db, IDeviceAuthorizationStore? store = null, IServiceProvider? services = null) =>
        new(db, store ?? _store, NullLogger<HouseholdDeviceService>.Instance, _clock, services);

    private HomeManagementDbContext ContextFor(Guid? tenantId, params IInterceptor[] interceptors)
    {
        var tenantProvider = new Mock<ITenantProvider>();
        tenantProvider.SetupGet(t => t.TenantId).Returns(tenantId);
        return new HomeManagementDbContext(
            new DbContextOptionsBuilder<HomeManagementDbContext>()
                .UseNpgsql(_fixture.ConnectionString)
                .AddInterceptors(interceptors)
                .Options,
            tenantProvider.Object);
    }

    /// <summary>
    /// Holds each context's first save until two contexts have reached theirs, so two redemptions
    /// both count the household before either saves its device.
    /// </summary>
    private sealed class SaveTogether(TaskCompletionSource bothArrived, StrongBox<int> arrivals) : SaveChangesInterceptor
    {
        private bool _held;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_held)
            {
                _held = true;
                if (Interlocked.Increment(ref arrivals.Value) == 2)
                {
                    bothArrived.SetResult();
                }
                await bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            return result;
        }
    }

    /// <summary>
    /// Deletes one device from another context just before the first save, as a refused
    /// redemption withdrawing its device would.
    /// </summary>
    private sealed class WithdrawOnFirstSave(Func<HomeManagementDbContext> other, Guid deviceId) : SaveChangesInterceptor
    {
        private int _saves;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _saves) == 1)
            {
                await using var db = other();
                await db.HouseholdDevices.IgnoreQueryFilters().Where(d => d.Id == deviceId).ExecuteDeleteAsync(cancellationToken);
            }
            return result;
        }
    }

    /// <summary>
    /// Holds each lookup by device code until two have been made, so two polls both see the
    /// sign-in as it was before either changed it.
    /// </summary>
    private sealed class BothReadStore(IDeviceAuthorizationStore inner) : IDeviceAuthorizationStore
    {
        private readonly TaskCompletionSource _bothRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public async Task<DeviceAuthorization?> FindByDeviceCodeHashAsync(string deviceCodeHash, CancellationToken cancellationToken = default)
        {
            var found = await inner.FindByDeviceCodeHashAsync(deviceCodeHash, cancellationToken);
            if (Interlocked.Increment(ref _reads) == 2)
            {
                _bothRead.SetResult();
            }
            await _bothRead.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            return found;
        }

        public Task<bool> TryAddAsync(DeviceAuthorization authorization, CancellationToken cancellationToken = default) =>
            inner.TryAddAsync(authorization, cancellationToken);

        public Task<DeviceAuthorization?> FindByUserCodeAsync(string userCode, CancellationToken cancellationToken = default) =>
            inner.FindByUserCodeAsync(userCode, cancellationToken);

        public Task<bool> TryReplaceAsync(DeviceAuthorization current, DeviceAuthorization updated, CancellationToken cancellationToken = default) =>
            inner.TryReplaceAsync(current, updated, cancellationToken);

        public Task<bool> TryRemoveAsync(DeviceAuthorization current, CancellationToken cancellationToken = default) =>
            inner.TryRemoveAsync(current, cancellationToken);
    }

    /// <summary>
    /// Lets the device poll straight after each of the first <c>times</c> lookups by user code, so
    /// a member's answer keeps being made against a sign-in that has since changed.
    /// </summary>
    private sealed class PollsAfterReadsStore(IDeviceAuthorizationStore inner, int times, Func<Task> poll) : IDeviceAuthorizationStore
    {
        public int Polls { get; private set; }

        public async Task<DeviceAuthorization?> FindByUserCodeAsync(string userCode, CancellationToken cancellationToken = default)
        {
            var found = await inner.FindByUserCodeAsync(userCode, cancellationToken);
            if (Polls < times)
            {
                Polls++;
                await poll();
            }
            return found;
        }

        public Task<bool> TryAddAsync(DeviceAuthorization authorization, CancellationToken cancellationToken = default) =>
            inner.TryAddAsync(authorization, cancellationToken);

        public Task<DeviceAuthorization?> FindByDeviceCodeHashAsync(string deviceCodeHash, CancellationToken cancellationToken = default) =>
            inner.FindByDeviceCodeHashAsync(deviceCodeHash, cancellationToken);

        public Task<bool> TryReplaceAsync(DeviceAuthorization current, DeviceAuthorization updated, CancellationToken cancellationToken = default) =>
            inner.TryReplaceAsync(current, updated, cancellationToken);

        public Task<bool> TryRemoveAsync(DeviceAuthorization current, CancellationToken cancellationToken = default) =>
            inner.TryRemoveAsync(current, cancellationToken);
    }

    /// <summary>
    /// Throws <c>failure</c> from the first removal, as an unreachable store or a cancelled poll would.
    /// </summary>
    private sealed class FailingRemoveStore(IDeviceAuthorizationStore inner, Exception failure) : IDeviceAuthorizationStore
    {
        private int _removes;

        public Task<bool> TryRemoveAsync(DeviceAuthorization current, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _removes) == 1
                ? throw failure
                : inner.TryRemoveAsync(current, cancellationToken);

        public Task<bool> TryAddAsync(DeviceAuthorization authorization, CancellationToken cancellationToken = default) =>
            inner.TryAddAsync(authorization, cancellationToken);

        public Task<DeviceAuthorization?> FindByUserCodeAsync(string userCode, CancellationToken cancellationToken = default) =>
            inner.FindByUserCodeAsync(userCode, cancellationToken);

        public Task<DeviceAuthorization?> FindByDeviceCodeHashAsync(string deviceCodeHash, CancellationToken cancellationToken = default) =>
            inner.FindByDeviceCodeHashAsync(deviceCodeHash, cancellationToken);

        public Task<bool> TryReplaceAsync(DeviceAuthorization current, DeviceAuthorization updated, CancellationToken cancellationToken = default) =>
            inner.TryReplaceAsync(current, updated, cancellationToken);
    }

    private sealed class ManualClock : TimeProvider
    {
        // Whole microseconds, which is all a Postgres timestamp keeps
        private DateTimeOffset _now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
