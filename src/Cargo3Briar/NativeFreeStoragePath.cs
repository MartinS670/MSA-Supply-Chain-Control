using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Prefabs;
using Game.Routes;
using Game.Simulation;
using Unity.Entities;
using CarLane = Game.Net.CarLane;
using ConnectionLane = Game.Net.ConnectionLane;
using PedestrianLane = Game.Net.PedestrianLane;
using TrackLane = Game.Net.TrackLane;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using Connected = Game.Routes.Connected;
using OutsideConnection = Game.Objects.OutsideConnection;
using RouteSegment = Game.Routes.Segment;
using StorageCompany = Game.Companies.StorageCompany;
using ProcessingCompany = Game.Companies.ProcessingCompany;

namespace Cargo3.Briar;

// Resolved native paths only. The calling game system owns scheduling, policy, economic request
// identity and the removal of the original native request during Commit.
internal static class NativeFreeStoragePath
{
    internal static bool Verified => GameCompatibility.Verified;

    internal sealed class Plan
    {
        internal readonly Entity Origin, Destination;
        internal readonly Resource Goods;
        internal readonly int Amount;
        internal int LegCount => Legs.Count;
        internal readonly List<NativeFreeStorageRules.Leg<Entity>> Legs;
        internal readonly Dictionary<Entity, NativeFreeStorageRules.BufferEdit<StorageTransferRequest>> Buffers;
        internal bool Attempted;

        internal Plan(Entity origin, Entity destination, Resource goods, int amount,
            List<NativeFreeStorageRules.Leg<Entity>> legs, Dictionary<Entity, NativeFreeStorageRules.BufferEdit<StorageTransferRequest>> buffers) =>
            (Origin, Destination, Goods, Amount, Legs, Buffers) = (origin, destination, goods, amount, legs, buffers);
    }

    internal static bool IsFreeStorage(EntityManager manager, Entity actor)
    {
        if (!UiActors.Exists(manager, actor) || !manager.HasComponent<StorageCompany>(actor) ||
            !manager.HasBuffer<StorageTransferRequest>(actor) || !manager.HasBuffer<Resources>(actor) ||
            !manager.HasComponent<PrefabRef>(actor) || manager.HasComponent<ProcessingCompany>(actor) ||
            manager.HasComponent<OutsideConnection>(actor))
            return false;

        Entity property = UiActors.Property(manager, actor);
        if (!UiActors.Exists(manager, property) || !manager.HasComponent<Building>(property) ||
            !manager.HasComponent<PrefabRef>(property) || manager.HasComponent<OutsideConnection>(property) ||
            manager.HasComponent<Game.Buildings.PostFacility>(property) ||
            manager.HasComponent<Game.Buildings.GarbageFacility>(property))
            return false;

        Entity prefab = manager.GetComponentData<PrefabRef>(actor).m_Prefab;
        Entity buildingPrefab = manager.GetComponentData<PrefabRef>(property).m_Prefab;
        if (!manager.HasComponent<StorageCompanyData>(prefab) || !manager.HasComponent<StorageLimitData>(prefab) ||
            manager.HasComponent<PostFacilityData>(buildingPrefab) || manager.HasComponent<GarbageFacilityData>(buildingPrefab) ||
            IsOtherService(manager, prefab) || IsOtherService(manager, buildingPrefab))
            return false;

        bool cargo = actor == property && manager.HasComponent<CargoTransportStation>(property) &&
            manager.HasComponent<CargoTransportStationData>(buildingPrefab);
        if (cargo)
            return true;
        return actor != property && manager.HasComponent<PropertyRenter>(actor) &&
            (manager.HasComponent<IndustrialProperty>(property) ||
             manager.HasComponent<IndustrialCompany>(actor) && !manager.HasComponent<OfficeCompany>(actor) &&
             !manager.HasComponent<CommercialCompany>(actor));
    }

    internal static bool IsOtherService(EntityManager manager, Entity prefab)
    {
        if (!manager.HasComponent<ServiceObjectData>(prefab))
            return false;
        var service = manager.GetComponentData<ServiceObjectData>(prefab).m_Service;
        return !manager.HasComponent<ServiceData>(service) ||
            manager.GetComponentData<ServiceData>(service).m_Service != Game.City.CityService.Transportation;
    }

    internal static bool TryPrepare(EntityManager manager, Entity owner, PathInformation info,
        DynamicBuffer<PathElement> path, Resource goods, int signedAmount,
        Func<Entity, Resource, BookingStock> stock, out Plan plan, out string reason)
    {
        reason = "route_not_current_or_owner_mismatch";
        plan = null;
        int length = path.Length;
        // Invalid/oversize paths have no side effects. The verified game cap for
        // sections is enforced again by the path splitter.
        if (!Verified || length == 0 || length > 32768 || info.m_Origin == info.m_Destination ||
            (info.m_State & (PathFlags.Pending | PathFlags.Failed | PathFlags.Obsolete | PathFlags.CachedObsolete)) != 0 ||
            !NativeFreeStorageRules.OwnerMatches(owner, info.m_Origin, info.m_Destination, signedAmount))
            return false;

        reason = "resource_not_single_inventory_good";
        ulong resourceFlag = unchecked((ulong)goods);
        if (goods <= Resource.Money || goods >= Resource.Last || (resourceFlag & (resourceFlag - 1)) != 0)
            return false;

        reason = "not_local_supply_storage";
        if (!IsFreeStorage(manager, info.m_Origin) || !IsFreeStorage(manager, info.m_Destination))
            return false;
        var legs = new List<NativeFreeStorageRules.Leg<Entity>>();
        if (!TryReadLegs(manager, info, path, legs, out reason))
            return false;

        int amount = Math.Abs(signedAmount);
        reason = "source_stock_is_reserved_or_unavailable";
        if (!NativeFreeStorageRules.HasSourceStock(stock(info.m_Origin, goods), amount))
            return false;
        var buffers = new Dictionary<Entity, NativeFreeStorageRules.BufferEdit<StorageTransferRequest>>(legs.Count + 1);
        var validated = new HashSet<Entity>();
        foreach (var leg in legs)
        {
            reason = "intermediate_storage_invalid_inactive_or_resource_unsupported";
            if (!Validate(leg.From) || !Validate(leg.To))
                return false;
            reason = "road_dispatch_cannot_reach_storage";
            if ((leg.Flags & NativeFreeStorageRules.Car) != 0 &&
                (!manager.HasBuffer<TripNeeded>(leg.From) || !manager.HasComponent<PropertyRenter>(leg.To)))
                return false;

            reason = "intermediate_storage_has_insufficient_room";
            if (NativeFreeStorageRules.NetRoom(stock(leg.To, goods)) < amount)
                return false;

            reason = "native_reservation_duplicate_negative_or_overflow";
            var flags = (StorageTransferFlags)leg.Flags;
            if (!PrepareRow(leg.From, leg.To, flags) ||
                !PrepareRow(leg.To, leg.From, flags | StorageTransferFlags.Incoming))
                return false;
        }

        reason = "";
        plan = new Plan(info.m_Origin, info.m_Destination, goods, amount, legs, buffers);
        return true;

        bool Validate(Entity actor)
        {
            if (!validated.Add(actor))
                return true;
            if (!IsFreeStorage(manager, actor))
                return false;
            var property = UiActors.Property(manager, actor);
            if (BuildingUtils.CheckOption(manager.GetComponentData<Building>(property), BuildingOption.Inactive))
                return false;
            var prefab = manager.GetComponentData<PrefabRef>(actor).m_Prefab;
            var stored = manager.GetComponentData<StorageCompanyData>(prefab);
            if (manager.HasBuffer<InstalledUpgrade>(actor))
                UpgradeUtils.CombineStats(manager, ref stored, manager.GetBuffer<InstalledUpgrade>(actor, true));
            return goods != Resource.NoResource && goods != Resource.Money && (stored.m_StoredResources & goods) == goods;
        }

        bool PrepareRow(Entity actor, Entity target, StorageTransferFlags flags)
        {
            var buffer = manager.GetBuffer<StorageTransferRequest>(actor, true);
            if (!buffers.TryGetValue(actor, out var changes))
                buffers.Add(actor, changes = new NativeFreeStorageRules.BufferEdit<StorageTransferRequest>(buffer.Length));
            if (buffer.Length != changes.OriginalLength || buffer.Length > 4096)
                return false;
            int index = -1;
            StorageTransferRequest before = default;
            for (int i = 0; i < buffer.Length; i++)
            {
                var row = buffer[i];
                if (row.m_Target != target || row.m_Resource != goods || row.m_Flags != flags)
                    continue;
                if (index >= 0)
                    return false;
                index = i;
                before = row;
            }

            if (!NativeFreeStorageRules.TryAddVolume(before.m_Amount, amount, out int updated))
                return false;
            var after = new StorageTransferRequest
            {
                m_Target = target, m_Resource = goods, m_Flags = flags, m_Amount = updated
            };
            changes.Rows.Add(new NativeFreeStorageRules.RowEdit<StorageTransferRequest>(index, before, after));
            if (index < 0)
                changes.Appends++;
            return true;
        }
    }

    internal static bool TryReadLegs(EntityManager manager, PathInformation info, DynamicBuffer<PathElement> path,
        List<NativeFreeStorageRules.Leg<Entity>> legs, out string reason)
    {
        reason = "native_booking_path_unverified";
        if (!Verified || path.Length == 0 || path.Length > 32768 || info.m_Origin == Entity.Null ||
            info.m_Destination == Entity.Null || info.m_Origin == info.m_Destination)
            return false;
        return TryReadPath(manager, path, out var steps, out reason) &&
            NativeFreeStorageRules.TrySplit(info.m_Origin, info.m_Destination, Entity.Null, steps, legs, out reason);
    }

    private static bool TryReadPath(EntityManager manager, DynamicBuffer<PathElement> path,
        out List<NativeFreeStorageRules.PathStep<Entity>> steps, out string reason)
    {
        // HandleCargoPath applies this exact component precedence. Its native
        // endpoint lookup has no cycle guard. Reject broken ownership here.
        steps = new List<NativeFreeStorageRules.PathStep<Entity>>();
        for (int i = 0; i < path.Length; i++)
        {
            Entity entity = path[i].m_Target;
            reason = "obsolete_path_element";
            if (!UiActors.Exists(manager, entity))
                return false;
            bool car = manager.HasComponent<CarLane>(entity);
            bool track = !car && manager.HasComponent<TrackLane>(entity);
            bool pedestrian = manager.HasComponent<PedestrianLane>(entity);
            bool segment = manager.HasComponent<RouteSegment>(entity);
            bool connection = !car && !track && !pedestrian && manager.HasComponent<ConnectionLane>(entity);
            // EXP/IMP checks route segments before pedestrian lanes and ignores
            // road geometry. Native path handling gives car/track lanes precedence.
            // A mixed archetype could expose different storage actors to the two mods.
            reason = "ambiguous_path_archetype";
            if (segment && (car || track || pedestrian || connection) || pedestrian && (car || track))
                return false;

            if (car)
                steps.Add(new NativeFreeStorageRules.PathStep<Entity>(NativeFreeStorageRules.Car));
            else if (track)
                steps.Add(new NativeFreeStorageRules.PathStep<Entity>(NativeFreeStorageRules.Track));
            else if (pedestrian)
            {
                reason = "pedestrian_lane_ownership_invalid";
                if (!TryStorageAnchor(manager, entity, afterFirstOwner: true, out Entity storage))
                    return false;
                if (storage != Entity.Null)
                    steps.Add(new NativeFreeStorageRules.PathStep<Entity>(0, storage));
            }
            else if (connection)
            {
                var flags = (int)manager.GetComponentData<ConnectionLane>(entity).m_Flags;
                int transport = (flags & 32) != 0 ? NativeFreeStorageRules.Car :
                    (flags & 64) != 0 ? NativeFreeStorageRules.Track : 0;
                if (transport != 0)
                    steps.Add(new NativeFreeStorageRules.PathStep<Entity>(transport));
            }
            else if (segment)
            {
                reason = "route_segment_storage_endpoints_unproven";
                if (!TrySegment(manager, entity, out Entity start, out Entity end))
                    return false;
                steps.Add(new NativeFreeStorageRules.PathStep<Entity>(NativeFreeStorageRules.Transport, start, end));
            }
        }
        reason = "";
        return true;
    }

    private static bool TrySegment(EntityManager manager, Entity entity, out Entity start, out Entity end)
    {
        start = end = Entity.Null;
        if (!manager.HasComponent<Owner>(entity))
            return false;
        Entity line = manager.GetComponentData<Owner>(entity).m_Owner;
        if (!UiActors.Exists(manager, line) || !manager.HasBuffer<RouteWaypoint>(line))
            return false;
        var waypoints = manager.GetBuffer<RouteWaypoint>(line, true);
        int index = manager.GetComponentData<RouteSegment>(entity).m_Index;
        if (index < 0 || index >= waypoints.Length || waypoints.Length < 2)
            return false;
        int next = index + 1 == waypoints.Length ? 0 : index + 1;
        return TryWaypoint(manager, waypoints[index].m_Waypoint, out start) &&
            TryWaypoint(manager, waypoints[next].m_Waypoint, out end) &&
            start != Entity.Null && end != Entity.Null && start != end;
    }

    private static bool TryWaypoint(EntityManager manager, Entity waypoint, out Entity actor)
    {
        actor = Entity.Null;
        return UiActors.Exists(manager, waypoint) && manager.HasComponent<Connected>(waypoint) &&
            TryStorageAnchor(manager, manager.GetComponentData<Connected>(waypoint).m_Connected,
                afterFirstOwner: false, out actor);
    }

    private static bool TryStorageAnchor(EntityManager manager, Entity anchor, bool afterFirstOwner, out Entity actor)
    {
        actor = Entity.Null;
        for (int depth = 0; depth < 32; depth++)
        {
            if (!UiActors.Exists(manager, anchor))
                return false;
            if (!afterFirstOwner)
            {
                if (manager.HasComponent<StorageCompany>(anchor))
                {
                    actor = anchor;
                    return true;
                }
                if (manager.HasBuffer<Renter>(anchor))
                    foreach (var renter in manager.GetBuffer<Renter>(anchor, true))
                        if (manager.HasComponent<StorageCompany>(renter.m_Renter))
                        {
                            actor = renter.m_Renter;
                            return UiActors.Exists(manager, actor);
                        }
            }
            if (!manager.HasComponent<Owner>(anchor))
                return true;
            anchor = manager.GetComponentData<Owner>(anchor).m_Owner;
            afterFirstOwner = false;
        }
        return false;
    }

    internal static void Commit(EntityManager manager, Plan plan, Action consumeRequest = null)
    {
        if (!Verified || plan == null || plan.Attempted)
            throw new InvalidOperationException("The free storage plan is unverified or already used.");
        plan.Attempted = true;

        NativeFreeStorageRules.Commit(plan.Buffers,
            actor => new BookingRows(manager.GetBuffer<StorageTransferRequest>(actor)), SameKey,
            (left, right) => SameKey(left, right) && left.m_Amount == right.m_Amount, consumeRequest);
    }

    private readonly struct BookingRows : NativeFreeStorageRules.IWritableRows<StorageTransferRequest>
    {
        private readonly DynamicBuffer<StorageTransferRequest> buffer;

        internal BookingRows(DynamicBuffer<StorageTransferRequest> buffer) => this.buffer = buffer;
        public int Count => buffer.Length;
        public StorageTransferRequest At(int index) => buffer[index];
        public void Set(int index, StorageTransferRequest row)
        {
            var target = buffer;
            target[index] = row;
        }
        public void Add(StorageTransferRequest row) => buffer.Add(row);
        public void Resize(int length) => buffer.ResizeUninitialized(length);
        public void EnsureCapacity(int length) => buffer.EnsureCapacity(length);
    }

    private static bool SameKey(StorageTransferRequest left, StorageTransferRequest right) =>
        left.m_Target == right.m_Target && left.m_Flags == right.m_Flags && left.m_Resource == right.m_Resource;
}
