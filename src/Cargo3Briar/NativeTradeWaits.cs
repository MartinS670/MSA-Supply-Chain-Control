using System.Collections.Generic;
using Game.Economy;
using Unity.Entities;

namespace Cargo3.Briar;

// Only tracks policy waits. The checkout wrappers clear the relevant keys
// after observing a native booking.
internal sealed class NativeTradeWaits
{
    private const int MaxActive = 65536;
    private const uint RetireAfter = TradePreference.FramesPerDay * 2;
    private readonly Dictionary<(Entity Owner, Resource Goods, bool Buy), Wait> waits = new();
    private readonly Queue<((Entity Owner, Resource Goods, bool Buy) Key, uint Frame)> expiry = new();

    private readonly record struct Wait(uint Started, (int Policy, int Options) Version,
        BriarRuntime.TradePolicyStamp Scope);

    internal bool HasAnyWait(uint frame)
    {
        Retire(frame);
        return waits.Count != 0;
    }

    internal bool HasWait(Entity owner, Resource goods, bool buying) =>
        TryGetCurrent((owner, goods, buying), out _);

    internal bool TryGetDeadline(Entity owner, Resource goods, bool buying, int minutes, out uint deadline)
    {
        if (minutes > 0 && TryGetCurrent((owner, goods, buying), out var wait))
        {
            deadline = unchecked(wait.Started + (uint)TradePreference.WaitFrames(minutes));
            return true;
        }
        deadline = 0;
        return false;
    }

    internal void Clear()
    {
        waits.Clear();
        expiry.Clear();
    }

    internal bool IsHolding(Entity owner, Resource goods, bool buying, int minutes, uint frame)
    {
        if (minutes <= 0)
            return false;

        var key = (owner, goods, buying);
        if (TryGetCurrent(key, out var wait))
        {
            if (unchecked(frame - wait.Started) < RetireAfter)
                return TradePreference.IsWaiting(frame, wait.Started, minutes, TradePreference.FramesPerDay);
            waits.Remove(key);
        }

        Retire(frame);
        expiry.Enqueue((key, frame));
        waits[key] = new Wait(frame, BriarRuntime.TradePolicyVersion,
            BriarRuntime.CaptureTradePolicy(owner, goods, buying));
        return true;
    }

    private bool TryGetCurrent((Entity Owner, Resource Goods, bool Buy) key, out Wait wait)
    {
        if (!waits.TryGetValue(key, out wait))
            return false;
        var version = BriarRuntime.TradePolicyVersion;
        if (wait.Version == version)
            return true;
        if (!wait.Scope.Equals(BriarRuntime.CaptureTradePolicy(key.Owner, key.Goods, key.Buy)))
        {
            waits.Remove(key);
            return false;
        }
        waits[key] = wait = wait with { Version = version };
        return true;
    }

    private void Retire(uint frame)
    {
        while (expiry.Count > 0 && (unchecked(frame - expiry.Peek().Frame) >= RetireAfter || expiry.Count >= MaxActive))
        {
            var expired = expiry.Dequeue();
            if (waits.TryGetValue(expired.Key, out var current) && current.Started == expired.Frame)
                waits.Remove(expired.Key);
        }

    }

    internal void Complete(Entity owner, Resource goods, bool buying) => waits.Remove((owner, goods, buying));
}
