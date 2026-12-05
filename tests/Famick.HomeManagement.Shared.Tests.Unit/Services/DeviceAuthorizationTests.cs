using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

/// <summary>
/// The user codes a member types, and the in-process store that holds device sign-ins until
/// they are answered.
/// </summary>
public class DeviceAuthorizationTests
{
    private readonly ManualClock _clock = new();

    [Fact]
    public void A_user_code_is_eight_letters_from_the_alphabet_without_look_alikes()
    {
        for (var i = 0; i < 200; i++)
        {
            var code = DeviceUserCodes.Generate();
            code.Should().HaveLength(8).And.MatchRegex("^[BCDFGHJKLMNPQRSTVWXZ]+$");
        }
        DeviceUserCodes.Alphabet.Should().NotContainAny("A", "E", "I", "O", "U", "Y", "0", "1");
    }

    [Theory]
    [InlineData("BCDF-GHJK", "BCDFGHJK")]
    [InlineData("bcdf ghjk", "BCDFGHJK")]
    [InlineData(" bcdfghjk ", "BCDFGHJK")]
    public void A_typed_code_ignores_case_spaces_and_the_hyphen(string typed, string stored)
    {
        DeviceUserCodes.Normalize(typed).Should().Be(stored);
        DeviceUserCodes.Format(stored).Should().Be("BCDF-GHJK");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("BCDF-GHJ")]
    [InlineData("BCDF-GHJKL")]
    [InlineData("BCDF-GHJA")]
    [InlineData("BCDF_GHJK")]
    public void Anything_else_is_not_a_code(string? typed)
    {
        DeviceUserCodes.Normalize(typed).Should().BeNull();
    }

    [Theory]
    [InlineData("203.0.113.5", "203.0.113.5")]
    [InlineData("::ffff:203.0.113.5", "203.0.113.5")]
    [InlineData("10.0.0.4", "local")]
    [InlineData("172.20.1.1", "local")]
    [InlineData("192.168.1.20", "local")]
    [InlineData("127.0.0.1", "local")]
    [InlineData("::1", "local")]
    [InlineData("fd12:3456::1", "local")]
    [InlineData("fe80::1", "local")]
    [InlineData("172.32.0.1", "172.32.0.1")]
    [InlineData("2001:db8:1:2::10", "20010db800010002/64")]
    public void A_network_is_an_ipv4_address_an_ipv6_64_or_local(string address, string network)
    {
        HouseholdDeviceService.NetworkOf(System.Net.IPAddress.Parse(address)).Should().Be(network);
    }

    [Fact]
    public async Task Only_the_caller_holding_the_current_value_can_change_or_remove_it()
    {
        var store = new MemoryDeviceAuthorizationStore(_clock);
        var started = Authorization("BCDFGHJK");
        await store.TryAddAsync(started);
        var approved = started with { Status = DeviceAuthorizationStatus.Approved, TenantId = Guid.NewGuid() };

        (await store.TryReplaceAsync(started, approved)).Should().BeTrue();
        (await store.TryReplaceAsync(started, started with { Status = DeviceAuthorizationStatus.Denied }))
            .Should().BeFalse("another caller changed it first");

        (await store.TryRemoveAsync(started)).Should().BeFalse();
        (await store.TryRemoveAsync(approved)).Should().BeTrue();
        (await store.TryRemoveAsync(approved)).Should().BeFalse("it can be removed once");
        (await store.FindByUserCodeAsync("BCDFGHJK")).Should().BeNull();
    }

    [Fact]
    public async Task A_sign_in_is_found_by_either_code_until_it_expires()
    {
        var store = new MemoryDeviceAuthorizationStore(_clock);
        var started = Authorization("BCDFGHJK");
        await store.TryAddAsync(started);

        (await store.FindByUserCodeAsync("BCDFGHJK")).Should().Be(started);
        (await store.FindByDeviceCodeHashAsync(started.DeviceCodeHash)).Should().Be(started);

        _clock.Advance(TimeSpan.FromMinutes(10));

        (await store.FindByUserCodeAsync("BCDFGHJK")).Should().BeNull();
        (await store.FindByDeviceCodeHashAsync(started.DeviceCodeHash)).Should().BeNull();
        (await store.TryReplaceAsync(started, started with { LastPolledAt = _clock.Now })).Should().BeFalse();
    }

    [Fact]
    public async Task A_user_code_in_use_is_refused_until_its_sign_in_expires()
    {
        var store = new MemoryDeviceAuthorizationStore(_clock);
        await store.TryAddAsync(Authorization("BCDFGHJK"));

        (await store.TryAddAsync(Authorization("BCDFGHJK"))).Should().BeFalse();

        _clock.Advance(TimeSpan.FromMinutes(10));
        (await store.TryAddAsync(Authorization("BCDFGHJK"))).Should().BeTrue();
    }

    [Fact]
    public async Task The_store_stops_taking_sign_ins_at_capacity_and_makes_room_as_they_expire()
    {
        var store = new MemoryDeviceAuthorizationStore(_clock);
        for (var i = 0; i < MemoryDeviceAuthorizationStore.Capacity; i++)
        {
            (await store.TryAddAsync(Authorization($"U{i}"))).Should().BeTrue();
        }

        (await store.TryAddAsync(Authorization("ONE-TOO-MANY"))).Should().BeFalse();

        _clock.Advance(TimeSpan.FromMinutes(10));
        (await store.TryAddAsync(Authorization("ONE-TOO-MANY"))).Should().BeTrue();
    }

    [Fact]
    public async Task A_sign_in_cannot_be_replaced_with_different_codes()
    {
        var store = new MemoryDeviceAuthorizationStore(_clock);
        var started = Authorization("BCDFGHJK");
        await store.TryAddAsync(started);

        var act = () => store.TryReplaceAsync(started, started with { UserCode = "ZZZZZZZZ" });

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private DeviceAuthorization Authorization(string userCode) =>
        new(FeedTokens.Hash(Guid.NewGuid().ToString()), userCode, "TV", _clock.Now.AddMinutes(10), 5);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

        public DateTime Now => _now.UtcDateTime;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
