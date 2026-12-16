using System;

namespace Cargo3.Briar;

internal readonly struct BookingStock
{
    internal readonly long Stock, Used, Capacity, Incoming, AllIncoming, Outgoing;

    internal BookingStock(long stock, long used, long capacity, long incoming, long allIncoming, long outgoing) =>
        (Stock, Used, Capacity, Incoming, AllIncoming, Outgoing) = (stock, used, capacity, incoming, allIncoming, outgoing);

    internal long ReceivingRoom(int maximum, bool capacityRequired)
    {
        long room = Capacity > 0 ? Capacity - Used - AllIncoming : capacityRequired ? 0 : long.MaxValue;
        if (maximum > 0)
            room = Math.Min(room, maximum - Stock - Incoming);
        return Math.Max(0, room);
    }

    internal long StorageReceivingRoom(int maximum)
    {
        // Freight storage can exceed its building capacity. The game stores
        // resource amounts and the total inventory in signed integers.
        if (Capacity <= 0 || Stock < 0 || Incoming < 0 || Used < 0 || AllIncoming < 0)
            return 0;
        long limit = maximum > 0 ? maximum : int.MaxValue;
        long resourceRoom = Math.Max(0, limit - Stock) - Incoming;
        long totalRoom = Math.Max(0, int.MaxValue - Used) - AllIncoming;
        return Math.Max(0, Math.Min(resourceRoom, totalRoom));
    }
}

internal readonly struct BookingTerms
{
    internal readonly int Target, Maximum, SellStart, Reserve, MinBatch, MaxBatch;
    internal readonly bool IndependentFlow;

    internal BookingTerms(int target = 0, int maximum = 0, int sellStart = 0, int reserve = 0,
        int minBatch = 0, int maxBatch = 0, bool independentFlow = false) =>
        (Target, Maximum, SellStart, Reserve, MinBatch, MaxBatch, IndependentFlow) =
            (target, maximum, sellStart, reserve, minBatch, maxBatch, independentFlow);
}

internal static class BookingVolume
{
    internal static int Limit(int request, BookingTerms seller, BookingTerms buyer, BookingStock from, BookingStock to,
        bool externalSeller, bool externalBuyer, bool storagePair, bool buyerStores, bool requireBuyerCapacity = false,
        bool allowStorageOverflow = false)
    {
        if (request <= 0)
            return 0;
        long allowed = request;
        int minimum = Math.Max(1, Math.Max(seller.MinBatch, buyer.MinBatch));
        if (seller.MaxBatch > 0)
            allowed = Math.Min(allowed, seller.MaxBatch);
        if (buyer.MaxBatch > 0)
            allowed = Math.Min(allowed, buyer.MaxBatch);
        if (!externalSeller)
        {
            long available = Math.Max(0, from.Stock - from.Outgoing);
            if (storagePair && seller.IndependentFlow && available < seller.SellStart)
                return 0;
            allowed = Math.Min(allowed, available - Math.Max(0, seller.Reserve));
        }
        if (!externalBuyer)
        {
            long room = allowStorageOverflow ? to.StorageReceivingRoom(buyer.Maximum) :
                to.ReceivingRoom(buyer.Maximum, buyerStores || requireBuyerCapacity);
            if (buyerStores && buyer.IndependentFlow && buyer.Target > 0)
                room = Math.Min(room, buyer.Target - to.Stock - to.Incoming + to.Outgoing);
            allowed = Math.Min(allowed, room);
        }
        return allowed >= minimum ? (int)allowed : 0;
    }
}
