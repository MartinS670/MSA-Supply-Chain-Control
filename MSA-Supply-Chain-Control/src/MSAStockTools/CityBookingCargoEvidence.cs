using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Routes;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;

namespace MSA.StockTools;

public sealed partial class StockToolUi
{
    private readonly record struct CityCargoLoad(long LoadedKg, bool Unresolved);
    private readonly record struct CityCargoWaypoint(Entity Waypoint, Entity Storage);
    private readonly record struct CityCargoLeg(Entity From, Entity To, bool Active);

    private sealed class CityCargoEvidence
    {
        private readonly Dictionary<CityBookingKey, long> pairs = new();
        private readonly Dictionary<CityBookingKey, long> premises = new();
        private readonly HashSet<CityBookingKey> possibleRouteLegs = new();
        private readonly HashSet<(Entity Actor, Resource Good, StorageTransferFlags Mode)> origins = new();
        private readonly HashSet<(Entity Actor, Resource Good, StorageTransferFlags Mode)> destinations = new();
        private readonly HashSet<(Resource Good, StorageTransferFlags Mode)> unlocated = new();
        private readonly Func<Entity, Entity>? getPremises;

        internal CityCargoEvidence() { }

        internal CityCargoEvidence(Func<Entity, Entity> getPremises) => this.getPremises = getPremises;

        internal CityCargoLoad Get(CityBookingKey key, long incomingOnlyKg)
        {
            pairs.TryGetValue(key, out long kg);
            var premiseKey = AtPremises(key);
            // The game deducts the loaded amount from the outgoing booking. If no end of a
            // moving load can be identified, only a residual incoming amount can cover that load.
            bool missingLocation = incomingOnlyKg > 0 && unlocated.Contains((key.Resource, key.Mode));
            bool possibleSamePremises = premises.TryGetValue(premiseKey, out long potentialKg) && potentialKg > kg;
            return new CityCargoLoad(kg, missingLocation || possibleSamePremises || possibleRouteLegs.Contains(premiseKey) ||
                origins.Contains((premiseKey.From, key.Resource, key.Mode)) ||
                destinations.Contains((premiseKey.To, key.Resource, key.Mode)));
        }

        internal void Add(CityCargoLeg leg, CityCargoWaypoint[]? route, Resource good, int kg, StorageTransferFlags mode)
        {
            if (!leg.Active || kg <= 0)
                return;
            if (leg.From != Entity.Null && leg.To != Entity.Null && leg.From != leg.To)
            {
                var key = new CityBookingKey(leg.From, leg.To, good, mode);
                AddPair(pairs, key, kg);
                AddPair(premises, AtPremises(key), kg);
                return;
            }
            if (leg.From != Entity.Null)
                origins.Add((Premises(leg.From), good, mode));
            if (leg.To != Entity.Null)
                destinations.Add((Premises(leg.To), good, mode));
            if (leg.From != Entity.Null || leg.To != Entity.Null)
                return;

            // Broken target information can still identify the service's adjacent freight legs.
            // Do not infer a delivery to every receiver reachable through another reservation.
            if (route != null)
            {
                Entity first = Entity.Null;
                Entity previous = Entity.Null;
                bool hasLeg = false;
                foreach (var waypoint in route)
                {
                    Entity storage = Premises(waypoint.Storage);
                    if (storage == Entity.Null || storage == previous)
                        continue;
                    if (first == Entity.Null)
                        first = storage;
                    if (previous != Entity.Null)
                    {
                        possibleRouteLegs.Add(new CityBookingKey(previous, storage, good, mode));
                        hasLeg = true;
                    }
                    previous = storage;
                }
                if (previous != first)
                    possibleRouteLegs.Add(new CityBookingKey(previous, first, good, mode));
                if (hasLeg)
                    return;
                if (first != Entity.Null)
                {
                    destinations.Add((first, good, mode));
                    return;
                }
            }
            unlocated.Add((good, mode));
        }

        private CityBookingKey AtPremises(CityBookingKey key) =>
            new(Premises(key.From), Premises(key.To), key.Resource, key.Mode);

        private Entity Premises(Entity actor) => actor == Entity.Null || getPremises == null ? actor : getPremises(actor);

        private static void AddPair(Dictionary<CityBookingKey, long> amounts, CityBookingKey key, int kg)
        {
            amounts.TryGetValue(key, out long previous);
            amounts[key] = checked(previous + kg);
        }
    }

    private CityCargoEvidence CaptureCityCargoEvidence()
    {
        var manager = EntityManager;
        var premises = new Dictionary<Entity, Entity>();
        var evidence = new CityCargoEvidence(AtPremises);
        var roots = new HashSet<Entity>();
        var seenParts = new HashSet<Entity>();
        var stations = new Dictionary<Entity, Entity>();
        var routes = new Dictionary<Entity, CityCargoWaypoint[]?>();
        var legs = new Dictionary<Entity, (CityCargoLeg Leg, CityCargoWaypoint[]? Route)>();
        using var vehicles = cityBookingCargoVehicles.ToEntityArray(Allocator.Temp);
        foreach (var vehicle in vehicles)
            roots.Add(ControllerOr(vehicle, vehicle));

        // Read a train's consist before considering unassigned component-bearing parts.
        foreach (var root in roots)
        {
            if (!Live(root) || !manager.HasBuffer<LayoutElement>(root))
                continue;
            ReadFreightPart(root, root);
            foreach (var part in manager.GetBuffer<LayoutElement>(root, true))
                ReadFreightPart(part.m_Vehicle, ControllerOr(part.m_Vehicle, root));
        }
        foreach (var vehicle in vehicles)
            ReadFreightPart(vehicle, ControllerOr(vehicle, vehicle));

        roots.Clear();
        seenParts.Clear();
        using var trucks = cityBookingTruckVehicles.ToEntityArray(Allocator.Temp);
        foreach (var truck in trucks)
            if (manager.HasComponent<DeliveryTruck>(truck))
                roots.Add(ControllerOr(truck, truck));
        foreach (var root in roots)
        {
            if (!Live(root) || !manager.HasBuffer<LayoutElement>(root))
                continue;
            ReadRoadPart(root, root);
            foreach (var part in manager.GetBuffer<LayoutElement>(root, true))
                ReadRoadPart(part.m_Vehicle, ControllerOr(part.m_Vehicle, root));
        }
        foreach (var truck in trucks)
            ReadRoadPart(truck, ControllerOr(truck, truck));
        return evidence;

        Entity ControllerOr(Entity part, Entity fallback)
        {
            if (Live(part) && manager.HasComponent<Controller>(part))
            {
                var controller = manager.GetComponentData<Controller>(part).m_Controller;
                if (Live(controller))
                    return controller;
            }
            return fallback;
        }

        void ReadFreightPart(Entity part, Entity root)
        {
            if (!Live(part) || !manager.HasBuffer<Resources>(part) || !seenParts.Add(part))
                return;
            foreach (var row in manager.GetBuffer<Resources>(part, true))
            {
                if (row.m_Amount <= 0 || !IsCityQueueResource(row.m_Resource))
                    continue;
                if (!legs.TryGetValue(root, out var activity))
                {
                    activity = ReadLeg(root);
                    legs.Add(root, activity);
                }
                evidence.Add(activity.Leg, activity.Route, row.m_Resource, row.m_Amount, StorageTransferFlags.Transport);
            }
        }

        void ReadRoadPart(Entity part, Entity root)
        {
            if (!Live(part) || !manager.HasComponent<DeliveryTruck>(part) || !seenParts.Add(part))
                return;
            var truck = manager.GetComponentData<DeliveryTruck>(part);
            if (!IsObservableCityTruckLoad(truck))
                return;

            Entity owner = manager.HasComponent<Owner>(root) ? manager.GetComponentData<Owner>(root).m_Owner : Entity.Null;
            Entity target = manager.HasComponent<Target>(root) ? manager.GetComponentData<Target>(root).m_Target : Entity.Null;
            Entity origin = Entity.Null;
            Entity destination = Entity.Null;
            if (manager.HasComponent<PathInformation>(root))
            {
                var path = manager.GetComponentData<PathInformation>(root);
                if ((path.m_State & (PathFlags.Pending | PathFlags.Failed | PathFlags.Obsolete | PathFlags.CachedObsolete)) == 0)
                {
                    origin = RoadEndpoint(path.m_Origin);
                    destination = RoadEndpoint(path.m_Destination);
                }
            }
            var flags = truck.m_State;
            if (part != root && manager.HasComponent<DeliveryTruck>(root))
            {
                // The controller drives the shared route. Its Returning flag can be ahead
                // of a trailer's delivery component on the frame the route changes.
                flags |= manager.GetComponentData<DeliveryTruck>(root).m_State & DeliveryTruckFlags.Returning;
            }
            var leg = ResolveCityRoadLeg(RoadEndpoint(owner), RoadEndpoint(target), origin, destination, flags);
            evidence.Add(leg, null, truck.m_Resource, truck.m_Amount, StorageTransferFlags.Car);
        }

        Entity RoadEndpoint(Entity actor) => Live(actor) && (manager.HasBuffer<StorageTransferRequest>(actor) ||
            manager.HasBuffer<Resources>(actor) || manager.HasComponent<Building>(actor)) ? actor : Entity.Null;

        Entity AtPremises(Entity actor)
        {
            if (!premises.TryGetValue(actor, out Entity property))
            {
                property = actor;
                if (Live(actor) && manager.HasComponent<PropertyRenter>(actor))
                {
                    var building = manager.GetComponentData<PropertyRenter>(actor).m_Property;
                    if (Live(building))
                        property = building;
                }
                premises.Add(actor, property);
            }
            return property;
        }

        (CityCargoLeg Leg, CityCargoWaypoint[]? Route) ReadLeg(Entity root)
        {
            var target = manager.HasComponent<Target>(root) ? manager.GetComponentData<Target>(root).m_Target : Entity.Null;
            var route = manager.HasComponent<CurrentRoute>(root) ? manager.GetComponentData<CurrentRoute>(root).m_Route : Entity.Null;
            var flags = manager.HasComponent<CargoTransport>(root)
                ? manager.GetComponentData<CargoTransport>(root).m_State : default;
            if (!routes.TryGetValue(route, out var waypoints))
            {
                waypoints = null;
                if (Live(route) && manager.HasBuffer<RouteWaypoint>(route))
                {
                    var buffer = manager.GetBuffer<RouteWaypoint>(route, true);
                    waypoints = new CityCargoWaypoint[buffer.Length];
                    for (int i = 0; i < buffer.Length; i++)
                    {
                        var waypoint = buffer[i].m_Waypoint;
                        var storage = Live(waypoint) && manager.HasComponent<Connected>(waypoint) ? StorageAt(waypoint) : Entity.Null;
                        waypoints[i] = new CityCargoWaypoint(waypoint, storage);
                    }
                }
                routes.Add(route, waypoints);
            }
            int index = Live(target) && manager.HasComponent<Waypoint>(target)
                ? manager.GetComponentData<Waypoint>(target).m_Index : -1;
            return (ResolveCityCargoLeg(target, StorageAt(target), route, index, waypoints, flags), waypoints);
        }

        Entity StorageAt(Entity target)
        {
            if (!stations.TryGetValue(target, out var station))
            {
                station = BookingStorageAtTarget(target);
                stations.Add(target, station);
            }
            return station;
        }
    }

    private static bool IsObservableCityTruckLoad(DeliveryTruck truck) =>
        truck.m_Amount > 0 && IsCityQueueResource(truck.m_Resource) &&
        (truck.m_State & (DeliveryTruckFlags.Loaded | DeliveryTruckFlags.DummyTraffic |
            DeliveryTruckFlags.UpkeepDelivery)) == DeliveryTruckFlags.Loaded;

    private static CityCargoLeg ResolveCityRoadLeg(Entity owner, Entity target, Entity pathOrigin, Entity pathDestination,
        DeliveryTruckFlags flags)
    {
        bool returns = (flags & (DeliveryTruckFlags.Returning | DeliveryTruckFlags.Buying)) != 0;
        if (returns)
        {
            // A loaded pickup and a returning load travel towards the vehicle owner.
            // The old outbound path must not attach that load to the reverse booking.
            Entity receiver = owner == Entity.Null ? target : owner;
            if (pathDestination == receiver && pathOrigin != receiver &&
                (flags & DeliveryTruckFlags.TransactionCancelled) == 0)
                return new CityCargoLeg(pathOrigin, receiver, true);
            return new CityCargoLeg(Entity.Null, receiver, true);
        }
        if (target != Entity.Null && pathDestination != Entity.Null && target != pathDestination)
            return new CityCargoLeg(owner, Entity.Null, true);
        Entity destination = pathDestination == Entity.Null ? target : pathDestination;
        if ((flags & DeliveryTruckFlags.TransactionCancelled) != 0 || destination == owner)
            return new CityCargoLeg(owner, Entity.Null, true);
        return new CityCargoLeg(owner, destination, true);
    }

    private static CityCargoLeg ResolveCityCargoLeg(Entity target, Entity station, Entity route, int index,
        CityCargoWaypoint[]? waypoints, CargoTransportFlags flags)
    {
        // Dummy traffic receives a synthetic Resources payload directly from LoadingResources.
        // Its payload does not represent a local paired booking.
        if ((flags & CargoTransportFlags.DummyTraffic) != 0)
            return default;
        bool boarding = (flags & CargoTransportFlags.Boarding) != 0;
        const CargoTransportFlags moving = CargoTransportFlags.EnRoute | CargoTransportFlags.Arriving;
        const CargoTransportFlags active = moving | CargoTransportFlags.Boarding | CargoTransportFlags.Returning;
        if (target == Entity.Null && route == Entity.Null && (flags & active) == 0)
            return default;

        // The native train, ship and aircraft boarding jobs unload at the current storage,
        // then load only for the next storage in the route. During travel the target is ahead.
        if (waypoints == null || index < 0 || index >= waypoints.Length || waypoints[index].Waypoint != target)
            return boarding ? new CityCargoLeg(station, Entity.Null, true) : new CityCargoLeg(Entity.Null, station, true);

        Entity to = boarding || station == Entity.Null ? NearbyStorage(1) : station;
        if (boarding)
            return new CityCargoLeg(station, to, true);
        if ((flags & moving) == 0 || (flags & CargoTransportFlags.Returning) != 0)
            return new CityCargoLeg(Entity.Null, to, true);
        return new CityCargoLeg(NearbyStorage(-1), to, true);

        Entity NearbyStorage(int direction)
        {
            int position = index;
            for (int visited = 0; visited < waypoints.Length; visited++)
            {
                position += direction;
                if (position == waypoints.Length) position = 0;
                if (position < 0) position = waypoints.Length - 1;
                if (waypoints[position].Storage != Entity.Null)
                    return waypoints[position].Storage;
            }
            return Entity.Null;
        }
    }
}
