using Famick.HomeManagement.Core.Interfaces;

namespace Famick.HomeManagement.Infrastructure.Services;

/// <summary>
/// In-process <see cref="IDeviceAuthorizationStore"/>. Right for a single self-hosted container;
/// a host that runs several instances registers a shared store instead, or a device could poll an
/// instance that never saw its approval.
/// </summary>
public sealed class MemoryDeviceAuthorizationStore : IDeviceAuthorizationStore
{
    /// <summary>
    /// Starting a sign-in needs no account, so the store has a ceiling. Expired entries are swept
    /// before it is checked; it would take this many live sign-ins in ten minutes to reach it.
    /// </summary>
    public const int Capacity = 10_000;

    private readonly object _gate = new();
    private readonly Dictionary<string, DeviceAuthorization> _byDeviceCodeHash = new();
    private readonly Dictionary<string, string> _deviceCodeHashByUserCode = new();
    private readonly TimeProvider _time;

    public MemoryDeviceAuthorizationStore() : this(TimeProvider.System)
    {
    }

    public MemoryDeviceAuthorizationStore(TimeProvider time)
    {
        _time = time;
    }

    public Task<bool> TryAddAsync(DeviceAuthorization authorization, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            SweepExpired();
            if (_byDeviceCodeHash.Count >= Capacity
                || _deviceCodeHashByUserCode.ContainsKey(authorization.UserCode)
                || _byDeviceCodeHash.ContainsKey(authorization.DeviceCodeHash))
            {
                return Task.FromResult(false);
            }
            _byDeviceCodeHash[authorization.DeviceCodeHash] = authorization;
            _deviceCodeHashByUserCode[authorization.UserCode] = authorization.DeviceCodeHash;
            return Task.FromResult(true);
        }
    }

    public Task<DeviceAuthorization?> FindByUserCodeAsync(string userCode, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_deviceCodeHashByUserCode.TryGetValue(userCode, out var hash)
                ? Live(hash)
                : null);
        }
    }

    public Task<DeviceAuthorization?> FindByDeviceCodeHashAsync(string deviceCodeHash, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(Live(deviceCodeHash));
        }
    }

    public Task<bool> TryReplaceAsync(DeviceAuthorization current, DeviceAuthorization updated, CancellationToken cancellationToken = default)
    {
        if (updated.DeviceCodeHash != current.DeviceCodeHash || updated.UserCode != current.UserCode)
        {
            throw new ArgumentException("A sign-in's codes cannot change.", nameof(updated));
        }

        lock (_gate)
        {
            if (!Equals(Live(current.DeviceCodeHash), current))
            {
                return Task.FromResult(false);
            }
            _byDeviceCodeHash[current.DeviceCodeHash] = updated;
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryRemoveAsync(DeviceAuthorization current, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!Equals(Live(current.DeviceCodeHash), current))
            {
                return Task.FromResult(false);
            }
            Remove(current);
            return Task.FromResult(true);
        }
    }

    private DeviceAuthorization? Live(string deviceCodeHash) =>
        _byDeviceCodeHash.TryGetValue(deviceCodeHash, out var authorization)
        && authorization.ExpiresAt > _time.GetUtcNow().UtcDateTime
            ? authorization
            : null;

    private void SweepExpired()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var expired in _byDeviceCodeHash.Values.Where(a => a.ExpiresAt <= now).ToList())
        {
            Remove(expired);
        }
    }

    private void Remove(DeviceAuthorization authorization)
    {
        _byDeviceCodeHash.Remove(authorization.DeviceCodeHash);
        _deviceCodeHashByUserCode.Remove(authorization.UserCode);
    }
}
