using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Moq;
using Xunit;

namespace Famick.HomeManagement.Shared.Tests.Unit.Services;

public class HeldLocksTests
{
    private readonly HeldLocks _held = new();
    private readonly Mock<IAsyncDisposable> _lock = new();
    private int _acquired;

    private Task<IAsyncDisposable> Acquire(string key = "household") =>
        _held.AcquireAsync(key, () =>
        {
            _acquired++;
            return Task.FromResult(_lock.Object);
        });

    [Fact]
    public async Task A_held_lock_is_handed_out_again_without_taking_it_twice()
    {
        await using var outer = await Acquire();
        await using var inner = await Acquire();

        _acquired.Should().Be(1);
    }

    [Fact]
    public async Task The_lock_goes_with_the_last_handle()
    {
        var outer = await Acquire();
        var inner = await Acquire();

        await inner.DisposeAsync();
        _lock.Verify(l => l.DisposeAsync(), Times.Never);

        await outer.DisposeAsync();
        _lock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task Handles_can_be_let_go_in_any_order()
    {
        var outer = await Acquire();
        var inner = await Acquire();

        await outer.DisposeAsync();
        _lock.Verify(l => l.DisposeAsync(), Times.Never);

        await inner.DisposeAsync();
        _lock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task Letting_go_of_a_handle_twice_counts_once()
    {
        var outer = await Acquire();
        var inner = await Acquire();

        await inner.DisposeAsync();
        await inner.DisposeAsync();

        _lock.Verify(l => l.DisposeAsync(), Times.Never);
        await outer.DisposeAsync();
        _lock.Verify(l => l.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task Once_released_it_is_taken_afresh()
    {
        await (await Acquire()).DisposeAsync();
        await (await Acquire()).DisposeAsync();

        _acquired.Should().Be(2);
        _lock.Verify(l => l.DisposeAsync(), Times.Exactly(2));
    }

    [Fact]
    public async Task Different_keys_are_taken_separately()
    {
        await using var a = await Acquire("one");
        await using var b = await Acquire("two");

        _acquired.Should().Be(2);
    }

    [Fact]
    public async Task A_lock_that_could_not_be_taken_is_not_held()
    {
        var failing = () => _held.AcquireAsync("household", () => throw new TimeoutException());

        await failing.Should().ThrowAsync<TimeoutException>();
        await (await Acquire()).DisposeAsync();
        _acquired.Should().Be(1);
    }
}
