using System;
using System.Collections.Generic;
using System.Linq;
using Game.Buildings;
using Game.Citizens;
using Game.Companies;
using Game.Economy;
using Unity.Entities;

namespace MSA.StockTools;

public sealed partial class StockToolUi
{
    private const byte NativeStorageTripPriority = 128;

    private readonly record struct CityRoadQueueEvidence(long QueuedKg, bool Ambiguous);

    private sealed class CityRoadQueueSnapshot
    {
        internal readonly Dictionary<CityBookingKey, CityRoadQueueEvidence> Evidence = new();
        internal readonly Dictionary<Entity, TripNeeded[]> Trips = new();
        internal readonly Dictionary<Entity, Resources[]> Stock = new();

        internal CityRoadQueueEvidence Get(CityBookingKey key) => Evidence.GetValueOrDefault(key);
    }

    private sealed record CityRoadQueueChange(Entity Actor, TripNeeded[] BeforeTrips, TripNeeded[] AfterTrips,
        Resources[] BeforeStock, Resources[] AfterStock);

    private CityRoadQueueSnapshot CaptureCityRoadQueue(IEnumerable<CityBookingKey> keys)
    {
        var manager = EntityManager;
        var snapshot = new CityRoadQueueSnapshot();
        var properties = new Dictionary<Entity, Entity>();
        foreach (var key in keys)
        {
            if (key.Mode != StorageTransferFlags.Car || !Live(key.From) || !Live(key.To) || key.From == key.To)
                continue;

            Entity sourceProperty = Property(key.From);
            Entity destinationProperty = Property(key.To);
            long queued = 0;
            bool ambiguous = false;
            foreach (var trip in Trips(key.From))
            {
                if (IsNativeStorageTrip(trip, key.To, key.Resource))
                    queued += trip.m_Data;
                else if (IsRelatedTrip(trip, key.To, destinationProperty, key.Resource, buying: false))
                    ambiguous = true;
            }
            if (sourceProperty != key.From && sourceProperty != Entity.Null)
                ambiguous |= Trips(sourceProperty).Any(trip =>
                    IsRelatedTrip(trip, key.To, destinationProperty, key.Resource, buying: false));

            // A company shopping trip starts at the receiver. Its stock settlement does not use this refund.
            ambiguous |= Trips(key.To).Any(trip =>
                IsRelatedTrip(trip, key.From, sourceProperty, key.Resource, buying: true));
            if (destinationProperty != key.To && destinationProperty != Entity.Null)
                ambiguous |= Trips(destinationProperty).Any(trip =>
                    IsRelatedTrip(trip, key.From, sourceProperty, key.Resource, buying: true));

            if (queued > 0)
            {
                if (!snapshot.Stock.TryGetValue(key.From, out var stock))
                {
                    if (manager.HasBuffer<Resources>(key.From))
                    {
                        stock = manager.GetBuffer<Resources>(key.From, true).AsNativeArray().ToArray();
                        snapshot.Stock.Add(key.From, stock);
                    }
                }
                ambiguous |= stock == null || !CanRefundCityRoadStock(stock, key.Resource, queued);
            }
            if (queued > 0 || ambiguous)
                snapshot.Evidence.Add(key, new CityRoadQueueEvidence(queued, ambiguous));
        }
        return snapshot;

        Entity Property(Entity actor)
        {
            if (!properties.TryGetValue(actor, out Entity property))
            {
                property = manager.HasComponent<PropertyRenter>(actor)
                    ? manager.GetComponentData<PropertyRenter>(actor).m_Property : actor;
                if (!Live(property))
                    property = Entity.Null;
                properties.Add(actor, property);
            }
            return property;
        }

        TripNeeded[] Trips(Entity actor)
        {
            if (!snapshot.Trips.TryGetValue(actor, out var rows))
            {
                rows = manager.HasBuffer<TripNeeded>(actor)
                    ? manager.GetBuffer<TripNeeded>(actor, true).AsNativeArray().ToArray() : Array.Empty<TripNeeded>();
                snapshot.Trips.Add(actor, rows);
            }
            return rows;
        }

        bool IsRelatedTrip(TripNeeded trip, Entity target, Entity targetProperty, Resource resource, bool buying)
        {
            return trip.m_Data > 0 && trip.m_Resource == resource && Live(trip.m_TargetAgent) &&
                (trip.m_TargetAgent == target || targetProperty != Entity.Null && Property(trip.m_TargetAgent) == targetProperty) &&
                (buying ? trip.m_Purpose == Game.Citizens.Purpose.CompanyShopping
                    : trip.m_Purpose is Game.Citizens.Purpose.StorageTransfer or Game.Citizens.Purpose.Exporting);
        }
    }

    // CarStorageTransferRequestSystem sets this exact purpose and priority, and deducts the same
    // positive quantity from physical stock and the outgoing reservation as it appends the trip.
    private static bool IsNativeStorageTrip(TripNeeded trip, Entity target, Resource goods) =>
        trip.m_Purpose == Game.Citizens.Purpose.StorageTransfer && trip.m_Priority == NativeStorageTripPriority &&
        trip.m_TargetAgent == target && trip.m_Resource == goods && trip.m_Data > 0;

    private static bool CanRefundCityRoadStock(Resources[] stock, Resource resource, long quantity)
    {
        int matches = 0;
        int previous = 0;
        foreach (var row in stock)
        {
            if (row.m_Resource != resource)
                continue;
            matches++;
            previous = row.m_Amount;
        }
        return matches <= 1 && previous >= 0 && quantity > 0 && quantity <= (long)int.MaxValue - previous;
    }

    private static CityRoadQueueChange[] PrepareCityRoadQueueChanges(CityRoadQueueSnapshot original,
        CityRoadQueueSnapshot current, IEnumerable<(CityBookingKey Key, long QueuedKg)> selected)
    {
        var changes = new List<CityRoadQueueChange>();
        foreach (var sender in selected.Where(row => row.QueuedKg > 0).GroupBy(row => row.Key.From))
        {
            if (!original.Trips.TryGetValue(sender.Key, out var originalTrips) ||
                !current.Trips.TryGetValue(sender.Key, out var trips) || !originalTrips.SequenceEqual(trips) ||
                !original.Stock.TryGetValue(sender.Key, out var originalStock) ||
                !current.Stock.TryGetValue(sender.Key, out var stock) || !originalStock.SequenceEqual(stock))
                throw new InvalidOperationException("A queued storage trip or its source stock changed. Open a new preview.");

            var targets = new Dictionary<(Entity Target, Resource Goods), long>();
            foreach (var (key, kilograms) in sender)
            {
                var previous = original.Get(key);
                var now = current.Get(key);
                if (key.Mode != StorageTransferFlags.Car || previous != now || now.Ambiguous || now.QueuedKg != kilograms ||
                    !targets.TryAdd((key.To, key.Resource), kilograms))
                    throw new InvalidOperationException("The queued storage trips changed. Open a new preview.");
            }
            changes.Add(PrepareCityRoadQueueChange(sender.Key, trips, stock, targets));
        }
        return changes.ToArray();
    }

    private static CityRoadQueueChange PrepareCityRoadQueueChange(Entity sender, TripNeeded[] trips, Resources[] stock,
        Dictionary<(Entity Target, Resource Goods), long> quantities)
    {
        var remaining = new Dictionary<(Entity Target, Resource Goods), long>(quantities);
        var afterTrips = new List<TripNeeded>(trips.Length);
        var refund = new Dictionary<Resource, long>();
        foreach (var trip in trips)
        {
            var key = (trip.m_TargetAgent, trip.m_Resource);
            if (!remaining.TryGetValue(key, out long expected) || !IsNativeStorageTrip(trip, key.Item1, key.Item2))
            {
                afterTrips.Add(trip);
                continue;
            }
            if (trip.m_Data > expected)
                throw new InvalidOperationException("The queued trip has more cargo than the verified release.");
            // Leave an exhausted entry so an extra trip for the same key is rejected.
            remaining[key] = expected - trip.m_Data;
            refund[trip.m_Resource] = refund.GetValueOrDefault(trip.m_Resource) + trip.m_Data;
        }
        if (remaining.Values.Any(quantity => quantity != 0))
            throw new InvalidOperationException("A queued storage trip has disappeared. Open a new preview.");

        var afterStock = stock.ToList();
        foreach (var quantity in refund)
        {
            if (!CanRefundCityRoadStock(stock, quantity.Key, quantity.Value))
                throw new InvalidOperationException("The refunded cargo cannot be represented in the source stock.");
            int index = afterStock.FindIndex(row => row.m_Resource == quantity.Key);
            var row = index < 0 ? new Resources { m_Resource = quantity.Key } : afterStock[index];
            row.m_Amount = checked(row.m_Amount + (int)quantity.Value);
            if (index < 0)
                afterStock.Add(row);
            else
                afterStock[index] = row;
        }
        return new CityRoadQueueChange(sender, trips, afterTrips.ToArray(), stock, afterStock.ToArray());
    }

    private void WriteCityRoadQueueChanges(CityRoadQueueChange[] changes, bool rollback) =>
        WriteCityRoadQueueChanges(changes, rollback,
            (actor, rows) => WriteBuffer(EntityManager.GetBuffer<TripNeeded>(actor), rows),
            (actor, rows) => WriteBuffer(EntityManager.GetBuffer<Resources>(actor), rows));

    private static void WriteCityRoadQueueChanges(CityRoadQueueChange[] changes, bool rollback,
        Action<Entity, TripNeeded[]> writeTrips, Action<Entity, Resources[]> writeStock)
    {
        Exception? rollbackError = null;
        foreach (var change in changes)
        {
            if (!rollback)
            {
                writeTrips(change.Actor, change.AfterTrips);
                writeStock(change.Actor, change.AfterStock);
                continue;
            }
            // A failed rollback on one buffer must not leave the other changed buffers unrestored.
            try { writeTrips(change.Actor, change.BeforeTrips); }
            catch (Exception error) { rollbackError ??= error; }
            try { writeStock(change.Actor, change.BeforeStock); }
            catch (Exception error) { rollbackError ??= error; }
        }
        if (rollbackError != null)
            throw new InvalidOperationException("The queued-trip stock or trip buffer could not be restored.", rollbackError);
    }
}
