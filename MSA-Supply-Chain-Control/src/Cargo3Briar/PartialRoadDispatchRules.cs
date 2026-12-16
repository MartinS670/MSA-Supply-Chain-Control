using System;

namespace Cargo3.Briar;

internal static class PartialRoadDispatchRules
{
    internal const int StorageReconciliationInterval = 64;

    // The verified simulation can run eight updates before its end-frame
    // commands materialize a queued truck. Leave at least eight ticks until
    // the next storage pass can reconcile its still-unspawned delivery.
    internal static bool HasReceiptPlaybackWindow(uint currentFrame, uint lastReconciliationFrame) =>
        unchecked(currentFrame - lastReconciliationFrame) <= StorageReconciliationInterval - 8;

    // Cargo2 fallback for an existing road reservation that the native
    // dispatcher cannot start until it has the entire outstanding amount.
    internal static int Amount(int booked, int stock, long buying, int maxTruck, int incoming)
    {
        if (booked <= 0 || stock <= 0 || buying < 0 || maxTruck <= 0 || incoming < booked)
            return 0;
        long available = stock - buying;
        return available > 0 && available < booked ? (int)Math.Min(available, maxTruck) : 0;
    }

    internal static bool TryPlan(int booked, int stock, long buying, int maxTruck, int incoming,
        out int sent, out int released, out int receiverIncoming)
    {
        sent = Amount(booked, stock, buying, maxTruck, incoming);
        if (TrySettle(booked, sent, incoming, out released, out receiverIncoming))
            return true;
        sent = 0;
        return false;
    }

    internal static bool TrySettle(int booked, int loaded, int incoming, out int released, out int receiverIncoming)
    {
        released = 0;
        receiverIncoming = incoming;
        if (loaded <= 0 || loaded >= booked || incoming < booked)
            return false;
        released = booked - loaded;
        return TryRelease(released, incoming, out receiverIncoming);
    }

    internal static bool TryRelease(int released, int incoming, out int receiverIncoming)
    {
        receiverIncoming = incoming;
        if (released <= 0 || incoming < released)
            return false;
        receiverIncoming = incoming - released;
        return true;
    }
}
