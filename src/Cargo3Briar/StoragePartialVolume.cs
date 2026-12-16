using System;

namespace Cargo3.Briar;

internal static class StoragePartialVolume
{
    internal const int MinimumQuantity = 1;

    // Match the native stock balance before its integer ratio drops partial loads.
    internal static long NativeLimit(bool cargo, bool buying, int requested, long perGoodsCapacity,
        long netStock, long requesterCapacity, long requesterNetStock)
    {
        if (cargo)
            return Math.Max(0, Math.Min(requested, buying ? netStock : perGoodsCapacity - netStock));

        long capacity = perGoodsCapacity + requesterCapacity;
        if (capacity <= 0)
            return 0;

        long balance = (perGoodsCapacity * requesterNetStock - requesterCapacity * netStock) / capacity;
        return Math.Max(0, buying ? -balance : balance);
    }

    internal static bool IsCandidate(int requested, long nativeLimit, int bookable) =>
        nativeLimit >= MinimumQuantity && nativeLimit < requested && bookable >= MinimumQuantity;
}
