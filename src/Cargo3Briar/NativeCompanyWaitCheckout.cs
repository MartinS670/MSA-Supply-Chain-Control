using System;
using System.Collections.Generic;
using Game.Citizens;
using Game.Economy;
using Unity.Entities;

namespace Cargo3.Briar;

// Compare the actual native trip queue immediately around the enabled buyer
// or exporter. CurrentTrading is written to the delayed command buffer.
internal sealed class NativeCompanyWaitCheckout
{
    private readonly List<Attempt> attempts = new();

    private readonly struct Attempt
    {
        internal readonly Entity Carrier, Seller, Buyer;
        internal readonly Resource Goods;
        internal readonly bool Buying;
        internal readonly int Quantity, Before;
        internal readonly uint Frame;
        internal readonly int Revision;

        internal Attempt(Entity carrier, Entity seller, Entity buyer, Resource goods, bool buying, int quantity,
            int before, uint frame, int revision) =>
            (Carrier, Seller, Buyer, Goods, Buying, Quantity, Before, Frame, Revision) =
            (carrier, seller, buyer, goods, buying, quantity, before, frame, revision);
    }

    internal bool HasPending => attempts.Count != 0;

    internal void Clear() => attempts.Clear();

    internal void Capture(EntityManager manager, Entity carrier, Entity seller, Entity buyer, Resource goods,
        bool buying, int quantity, uint frame, int revision)
    {
        var target = buying ? seller : buyer;
        int count = manager.Exists(carrier) && manager.Exists(target) && manager.HasBuffer<TripNeeded>(carrier)
            ? manager.GetBuffer<TripNeeded>(carrier, true).Length : -1;
        if (count >= 0)
            attempts.Add(new Attempt(carrier, seller, buyer, goods, buying, quantity, count, frame, revision));
    }

    internal void Confirm(EntityManager manager, uint frame, int revision,
        Action<Entity, Entity, Entity, Resource, int> complete)
    {
        try
        {
            foreach (var attempt in attempts)
            {
                var target = attempt.Buying ? attempt.Seller : attempt.Buyer;
                if (attempt.Frame != frame || attempt.Revision != revision)
                    continue;
                int booked = ReadNewTrip(manager, attempt, target);
                if (booked != 0)
                    complete(attempt.Carrier, attempt.Seller, attempt.Buyer, attempt.Goods, booked);
            }
        }
        finally { Clear(); }
    }

    private static int ReadNewTrip(EntityManager manager, Attempt attempt, Entity target)
    {
        if (!manager.Exists(attempt.Carrier) || !manager.Exists(target) ||
            !manager.HasBuffer<TripNeeded>(attempt.Carrier))
            return 0;

        // The native commercial checkout appends to the same carrier's trip
        // buffer. Confirm the actual added amount, which can still be below
        // Cargo's proposed authorization after the native job's own checks.
        var trips = manager.GetBuffer<TripNeeded>(attempt.Carrier, true);
        int quantity = 0;
        for (int index = attempt.Before; index < trips.Length; index++)
        {
            var trip = trips[index];
            bool purpose = attempt.Buying
                ? trip.m_Purpose is Game.Citizens.Purpose.Shopping or Game.Citizens.Purpose.CompanyShopping
                : trip.m_Purpose == Game.Citizens.Purpose.Exporting;
            if (!purpose || trip.m_TargetAgent != target || trip.m_Resource != attempt.Goods)
                continue;
            if (quantity != 0 || trip.m_Data <= 0 || trip.m_Data > attempt.Quantity)
                return 0;
            quantity = trip.m_Data;
        }
        return quantity;
    }
}
