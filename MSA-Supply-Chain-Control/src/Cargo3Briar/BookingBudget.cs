using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using OutsideConnection = Game.Objects.OutsideConnection;
using ProcessingCompany = Game.Companies.ProcessingCompany;
using StorageCompany = Game.Companies.StorageCompany;
using Temp = Game.Tools.Temp;

namespace Cargo3.Briar;

internal sealed class BookingBudget
{
    private readonly World world;
    private readonly SimulationSystem simulation;
    private readonly ResourceSystem resources;
    private readonly Dictionary<(Entity Actor, Resource Goods), long> stagedOut = new(), stagedIn = new();
    private readonly Dictionary<Entity, long> stagedRoom = new();
    private readonly Dictionary<(Entity Seller, Entity Buyer, Resource Goods), (bool Buyer, long Amount)> initiated = new();
    private readonly Dictionary<(Entity Actor, Resource Goods),
        (BookingStock Stock, NativeFreeStorageRules.Claims DirectClaimsIncluded)> stocks = new();
    private readonly Dictionary<(Entity Actor, Resource Goods), long> directStorageIn = new(), directStorageOut = new();
    private readonly Dictionary<Entity, long> directStorageRoom = new();
    private readonly Dictionary<Entity, uint> pendingCarriers = new();
    private readonly Dictionary<Entity, List<TripClaim>> tripsByActor = new();
    private readonly Stack<List<TripClaim>> spareTripLists = new();
    private readonly Dictionary<(Entity Other, Resource Goods, bool Incoming), long> roadBooked = new();
    private readonly Dictionary<(Entity Other, Resource Goods, bool Incoming, bool Storage), long> roadObserved = new();
    private readonly HashSet<Entity> vehicleParts = new();
    private readonly List<Entity> retired = new();
    private readonly Dictionary<Resource, bool> physicalGoods = new();
    private readonly EntityQuery companyTrips;
    private NativeProducerShipments producer;
    private uint frame = uint.MaxValue;
    private bool initialTrips;
    private bool tripsRead;

    private readonly struct TripClaim
    {
        internal readonly Entity Other;
        internal readonly Resource Goods;
        internal readonly bool Incoming;
        internal readonly int Amount;

        internal TripClaim(Entity other, Resource goods, bool incoming, int amount) =>
            (Other, Goods, Incoming, Amount) = (other, goods, incoming, amount);
    }

    internal EntityManager Manager { get; }

    internal BookingBudget(World world)
    {
        this.world = world;
        Manager = world.EntityManager;
        simulation = world.GetOrCreateSystemManaged<SimulationSystem>();
        resources = world.GetOrCreateSystemManaged<ResourceSystem>();
        companyTrips = Manager.CreateEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<TripNeeded>(), ComponentType.ReadOnly<CompanyData>() },
            None = new[] { ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<Deleted>(),
                ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>() }
        });
    }

    internal void Reset()
    {
        frame = uint.MaxValue;
        initialTrips = tripsRead = false;
        pendingCarriers.Clear();
        ClearTripClaims();
        stocks.Clear();
        physicalGoods.Clear();
        stagedOut.Clear();
        stagedIn.Clear();
        stagedRoom.Clear();
        initiated.Clear();
        ClearDirectStorage();
    }

    internal void WatchTrips(Entity actor)
    {
        if (pendingCarriers.Count < 2048 || pendingCarriers.ContainsKey(actor))
            pendingCarriers[actor] = simulation.frameIndex;
    }

    internal bool TryQueuedCompanyPickups(Entity seller, Resource goods, out long amount)
    {
        amount = 0;
        // The normal planner seeds the company-trip index once. Do not start a
        // second pass over every company in a road-dispatch update.
        if (!initialTrips)
            return false;
        RefreshFrame();
        ReadPendingTrips();
        if (tripsByActor.TryGetValue(seller, out var claims))
            foreach (var claim in claims)
                if (!claim.Incoming && claim.Goods == goods)
                    amount += claim.Amount;
        return true;
    }

    internal void RefreshPhysicalStock() => stocks.Clear();

    internal BookingStock OpeningStock(Entity actor, Resource goods, bool includeStaged = false)
    {
        RefreshFrame();
        return ReadStock(actor, goods, includeStaged);
    }

    internal bool HasPotentialAdditionalCommitment(Entity actor, Resource goods, bool incoming, bool outgoing)
    {
        if (!incoming && !outgoing)
            return false;
        RefreshFrame();
        var key = (actor, goods);
        if (incoming && stagedIn.GetValueOrDefault(key) > 0 || outgoing && stagedOut.GetValueOrDefault(key) > 0)
            return true;
        if (Manager.HasBuffer<GuestVehicle>(actor) && Manager.GetBuffer<GuestVehicle>(actor, true).Length > 0 ||
            incoming && Manager.HasBuffer<OwnedVehicle>(actor) && Manager.GetBuffer<OwnedVehicle>(actor, true).Length > 0)
            return true;

        // Uses the same per-frame company-trip index as the full stock snapshot.
        ReadPendingTrips();
        if (tripsByActor.TryGetValue(actor, out var claims))
            foreach (var claim in claims)
                if (claim.Goods == goods && (claim.Incoming ? incoming : outgoing))
                    return true;
        return false;
    }

    internal void Release(Entity seller, Entity buyer, Resource goods, int amount)
    {
        if (frame != simulation.frameIndex)
            return;
        ReleaseStagedStock(seller, buyer, goods, amount);
        var pair = (seller, buyer, goods);
        if (initiated.TryGetValue(pair, out var prior))
        {
            if (prior.Amount <= amount) initiated.Remove(pair);
            else initiated[pair] = (prior.Buyer, prior.Amount - amount);
        }
    }

    internal BookingStock BeforeDirectStorage(Entity actor, Resource goods, Entity seller, Entity buyer, int provisional)
    {
        var stock = ReadStock(actor, goods, includeStaged: true);
        long ownIncoming = actor == buyer ? provisional : 0;
        long ownOutgoing = actor == seller ? provisional : 0;
        return new BookingStock(stock.Stock, stock.Used, stock.Capacity,
            stock.Incoming - ownIncoming, stock.AllIncoming - ownIncoming, stock.Outgoing - ownOutgoing);
    }

    internal void CompleteDirectStorage(NativeFreeStoragePath.Plan plan)
    {
        // Keep the direction lock. Move the provisional end-point holds onto
        // actual path legs, including transit actors and shared receiving rooms.
        ReleaseStagedStock(plan.Origin, plan.Destination, plan.Goods, plan.Amount);
        foreach (var leg in plan.Legs)
        {
            Add(directStorageOut, (leg.From, plan.Goods), plan.Amount);
            Add(directStorageIn, (leg.To, plan.Goods), plan.Amount);
            Add(directStorageRoom, leg.To, plan.Amount);
        }
    }

    private void ReleaseStagedStock(Entity seller, Entity buyer, Resource goods, int amount)
    {
        Deduct(stagedOut, (seller, goods), amount);
        Deduct(stagedIn, (buyer, goods), amount);
        Deduct(stagedRoom, buyer, amount);
    }

    internal int Limit(Entity seller, Entity buyer, Resource goods, int requested, bool stage, bool initiatorBuys,
        out bool volumeChecked, bool requirePhysicalBudget = false, bool usePolicyVolume = true,
        bool requireBuyerCapacity = false, bool keepStorageCapacity = false)
    {
        volumeChecked = false;
        if (requested <= 0)
            return 0;
        var sellerProperty = BriarRuntime.Property(seller);
        var buyerProperty = BriarRuntime.Property(buyer);
        var sellerRule = usePolicyVolume ? BriarRuntime.VolumeRule(sellerProperty, goods) : null;
        var buyerRule = usePolicyVolume ? BriarRuntime.VolumeRule(buyerProperty, goods) : null;
        int? sellerMinimum = BriarRuntime.StockMinimumOverride(sellerProperty, goods);
        int? buyerMinimum = BriarRuntime.StockMinimumOverride(buyerProperty, goods);
        producer ??= world.GetExistingSystemManaged<NativeProducerShipments>();
        bool producerFloor = usePolicyVolume && producer?.HasOutputFloor(seller, goods) == true;
        if (sellerRule == null && buyerRule == null && sellerMinimum is null or 0 && buyerMinimum is null or 0 &&
            !producerFloor && !requirePhysicalBudget)
            return requested;

        RefreshFrame();
        if (!IsPhysical(goods))
            return requirePhysicalBudget ? 0 : requested;
        volumeChecked = true;
        var pair = (seller, buyer, goods);
        if (stage && initiated.TryGetValue(pair, out var priorDirection) && priorDirection.Buyer != initiatorBuys)
            return 0;
        bool outsideSeller = Manager.HasComponent<OutsideConnection>(seller);
        bool outsideBuyer = Manager.HasComponent<OutsideConnection>(buyer);
        bool buyerStores = Manager.HasComponent<StorageCompany>(buyer);
        bool storagePair = buyerStores && Manager.HasComponent<StorageCompany>(seller);
        bool allowStorageOverflow = !keepStorageCapacity && !outsideBuyer && buyerStores &&
            (Manager.HasComponent<CargoTransportStation>(buyer) ||
             Manager.HasComponent<PropertyRenter>(buyer) && !Manager.HasComponent<ProcessingCompany>(buyer));
        var from = outsideSeller ? default : ReadStock(seller, goods, stage);
        var to = outsideBuyer ? default : ReadStock(buyer, goods, stage);
        var key = (buyer, goods);
        int allowed = BookingVolume.Limit(requested, Terms(sellerRule, sellerMinimum),
            Terms(buyerRule, buyerMinimum), from, to,
            outsideSeller, outsideBuyer, storagePair, buyerStores, requireBuyerCapacity, allowStorageOverflow);
        if (allowed > 0 && producerFloor && allowed < producer.RequiredOutputFloor(seller, goods,
            Math.Max(0, from.Stock - from.Outgoing), from.Used + from.AllIncoming, from.Capacity))
            return 0;
        if (stage && allowed > 0)
        {
            initiated[pair] = (initiatorBuys, initiated.GetValueOrDefault(pair).Amount + allowed);
            if (!outsideSeller) Add(stagedOut, (seller, goods), allowed);
            if (!outsideBuyer)
            {
                Add(stagedIn, key, allowed);
                Add(stagedRoom, buyer, allowed);
            }
        }
        return allowed;
    }

    internal static BookingTerms Terms(PolicyRule rule, int? configuredMinimum)
    {
        if (rule == null)
            return new BookingTerms(minBatch: configuredMinimum ?? 0);
        var resolved = rule.NativeStock;
        return resolved is { Valid: true }
            ? new BookingTerms(resolved.Target, resolved.Maximum, resolved.SellStart, resolved.Reserve,
                configuredMinimum ?? resolved.MinBatch, resolved.MaxBatch, resolved.IndependentFlow)
            : new BookingTerms(rule.Target, rule.Maximum, rule.SellStart, rule.Reserve,
                configuredMinimum ?? rule.MinBatch, rule.MaxBatch,
                rule.IndependentFlow);
    }

    private void RefreshFrame()
    {
        uint current = simulation.frameIndex;
        if (frame != current)
        {
            frame = current;
            stocks.Clear();
            stagedOut.Clear();
            stagedIn.Clear();
            stagedRoom.Clear();
            initiated.Clear();
            ClearDirectStorage();
            tripsRead = false;
        }
    }

    private void ClearDirectStorage()
    {
        directStorageIn.Clear();
        directStorageOut.Clear();
        directStorageRoom.Clear();
    }

    internal bool IsPhysical(Resource goods)
    {
        ulong bits = (ulong)goods;
        if (bits == 0 || (bits & (bits - 1)) != 0 || goods is Resource.Money or Resource.Last ||
            !BriarRuntime.ManagesTradeResource(goods))
            return false;
        if (physicalGoods.TryGetValue(goods, out bool value))
            return value;
        Entity prefab = resources.GetPrefabs()[goods];
        value = Manager.HasComponent<ResourceData>(prefab) && Manager.GetComponentData<ResourceData>(prefab).m_Weight > 0;
        physicalGoods.Add(goods, value);
        return value;
    }

    private BookingStock ReadStock(Entity actor, Resource goods, bool includeStaged)
    {
        var key = (actor, goods);
        bool hasDirectClaims = directStorageRoom.Count != 0;
        var directClaims = hasDirectClaims ? new NativeFreeStorageRules.Claims(directStorageIn.GetValueOrDefault(key),
            directStorageRoom.GetValueOrDefault(actor), directStorageOut.GetValueOrDefault(key)) : default;
        if (!stocks.TryGetValue(key, out var cached))
        {
            // A freshly read buffer already includes earlier direct commits.
            cached = (Snapshot(actor, goods), directClaims);
            stocks[key] = cached;
        }
        var stock = hasDirectClaims ? directClaims.ApplySince(cached.Stock, cached.DirectClaimsIncluded) : cached.Stock;
        if (!includeStaged)
            return stock;
        return new BookingStock(stock.Stock, stock.Used, stock.Capacity,
            stock.Incoming + stagedIn.GetValueOrDefault(key), stock.AllIncoming + stagedRoom.GetValueOrDefault(actor),
            stock.Outgoing + stagedOut.GetValueOrDefault(key));
    }

    private BookingStock Snapshot(Entity actor, Resource goods)
    {
        if (!Manager.HasBuffer<Resources>(actor))
            return default;
        var stored = Manager.GetBuffer<Resources>(actor, true);
        long used = UsedStock(stored);
        long units = EconomyUtils.GetResources(goods, stored);
        long incoming = 0, outgoing = 0, allIncoming = 0;
        roadBooked.Clear();
        roadObserved.Clear();
        vehicleParts.Clear();
        if (Manager.HasBuffer<StorageTransferRequest>(actor))
        {
            foreach (var booking in Manager.GetBuffer<StorageTransferRequest>(actor, true))
            {
                if (booking.m_Amount <= 0 || !IsPhysical(booking.m_Resource))
                    continue;
                bool receiving = (booking.m_Flags & StorageTransferFlags.Incoming) != 0;
                if ((booking.m_Flags & StorageTransferFlags.Car) != 0)
                    Add(roadBooked, (booking.m_Target, booking.m_Resource, receiving), booking.m_Amount);
                if (receiving)
                {
                    allIncoming += booking.m_Amount;
                    if (booking.m_Resource == goods) incoming += booking.m_Amount;
                }
                else if (booking.m_Resource == goods)
                    outgoing += booking.m_Amount;
            }
        }
        if (Manager.HasBuffer<GuestVehicle>(actor))
            foreach (var guest in Manager.GetBuffer<GuestVehicle>(actor, true))
                ObserveTruck(actor, guest.m_Vehicle, owned: false);
        if (Manager.HasBuffer<OwnedVehicle>(actor))
            foreach (var own in Manager.GetBuffer<OwnedVehicle>(actor, true))
                ObserveTruck(actor, own.m_Vehicle, owned: true);

        ReadPendingTrips();
        if (tripsByActor.TryGetValue(actor, out var promises))
            foreach (var promise in promises)
                if (promise.Incoming || promise.Goods == goods)
                    Add(roadObserved, (promise.Other, promise.Goods, promise.Incoming, false), promise.Amount);
        foreach (var row in roadObserved)
        {
            // Only a native storage-transfer lorry can overlap a road booking.
            var key = (row.Key.Other, row.Key.Goods, row.Key.Incoming);
            long covered = row.Key.Storage ? roadBooked.GetValueOrDefault(key) : 0;
            var uncovered = Math.Max(0, row.Value - covered);
            if (row.Key.Incoming)
            {
                allIncoming += uncovered;
                if (row.Key.Goods == goods) incoming += uncovered;
            }
            else if (row.Key.Goods == goods)
                outgoing += uncovered;
        }
        return new BookingStock(units, used, Capacity(actor), incoming, allIncoming, outgoing);
    }

    internal long UsedStock(DynamicBuffer<Resources> stored)
    {
        long used = 0;
        foreach (var row in stored)
            if (row.m_Amount > 0 && IsPhysical(row.m_Resource))
                used += row.m_Amount;
        return used;
    }

    private void ObserveTruck(Entity actor, Entity vehicle, bool owned)
    {
        if (!TryTruck(vehicle, out var truck) || !Manager.HasComponent<Target>(vehicle) ||
            !Manager.HasComponent<Owner>(vehicle))
            return;
        var target = Manager.GetComponentData<Target>(vehicle).m_Target;
        var owner = Manager.GetComponentData<Owner>(vehicle).m_Owner;
        if (owned && owner != actor || !owned && target != actor || owner == Entity.Null || target == Entity.Null)
            return;
        bool buying = (truck.m_State & DeliveryTruckFlags.Buying) != 0;
        bool loaded = (truck.m_State & DeliveryTruckFlags.Loaded) != 0;
        bool storage = (truck.m_State & DeliveryTruckFlags.StorageTransfer) != 0;
        // Exporting trucks have Loaded but need not have Delivering. An owned
        // delivery has already deducted the goods and is only incoming at its target.
        if (owned ? !buying : owner == actor || buying == loaded)
            return;
        Entity other = owned ? target : owner;
        bool incoming = owned || loaded;

        if (Manager.HasBuffer<LayoutElement>(vehicle))
        {
            var layout = Manager.GetBuffer<LayoutElement>(vehicle, true);
            foreach (var part in layout)
                RecordTruckPart(part.m_Vehicle, other, incoming, storage);
        }
        RecordTruckPart(vehicle, other, incoming, storage);
    }

    private void RecordTruckPart(Entity vehicle, Entity other, bool incoming, bool storage)
    {
        if (vehicleParts.Add(vehicle) && TryTruck(vehicle, out var truck) && truck.m_Amount > 0 &&
            IsPhysical(truck.m_Resource))
            Add(roadObserved, (other, truck.m_Resource, incoming, storage), truck.m_Amount);
    }

    private bool TryTruck(Entity entity, out Game.Vehicles.DeliveryTruck truck)
    {
        truck = default;
        if (entity == Entity.Null || !Manager.Exists(entity) || !Manager.HasComponent<Game.Vehicles.DeliveryTruck>(entity) ||
            Manager.HasComponent<Deleted>(entity) || Manager.HasComponent<Destroyed>(entity))
            return false;
        truck = Manager.GetComponentData<Game.Vehicles.DeliveryTruck>(entity);
        return (truck.m_State & (DeliveryTruckFlags.TransactionCancelled | DeliveryTruckFlags.DummyTraffic |
            DeliveryTruckFlags.UpkeepDelivery)) == 0;
    }

    private void ReadPendingTrips()
    {
        if (tripsRead)
            return;
        tripsRead = true;
        ClearTripClaims();
        if (!initialTrips)
        {
            initialTrips = true;
            using var companies = companyTrips.ToEntityArray(Allocator.Temp);
            foreach (var actor in companies)
            {
                if (pendingCarriers.Count >= 2048)
                    break;
                if (TryReadTrips(actor))
                    pendingCarriers[actor] = frame;
            }
            return;
        }
        retired.Clear();
        foreach (var row in pendingCarriers)
            if (!TryReadTrips(row.Key) && unchecked(frame - row.Value) > 32)
                retired.Add(row.Key);
        foreach (var actor in retired)
            pendingCarriers.Remove(actor);
    }

    private bool TryReadTrips(Entity actor)
    {
        if (!Manager.Exists(actor) || !Manager.HasBuffer<TripNeeded>(actor))
            return false;
        bool found = false;
        foreach (var trip in Manager.GetBuffer<TripNeeded>(actor, true))
        {
            if (trip.m_Data <= 0 || trip.m_TargetAgent == Entity.Null || !IsPhysical(trip.m_Resource))
                continue;
            if (trip.m_Purpose == Game.Citizens.Purpose.CompanyShopping)
                AddTrip(trip.m_TargetAgent, actor, trip.m_Resource, trip.m_Data);
            else if (trip.m_Purpose == Game.Citizens.Purpose.Exporting)
                // HandleExportsJob already withdraws loaded export stock during
                // acceptance, before the queued truck is spawned.
                AddTripClaim(trip.m_TargetAgent, new TripClaim(actor, trip.m_Resource, true, trip.m_Data));
            else
                continue;
            found = true;
        }
        return found;
    }

    private void AddTrip(Entity seller, Entity buyer, Resource goods, int amount)
    {
        AddTripClaim(seller, new TripClaim(buyer, goods, false, amount));
        AddTripClaim(buyer, new TripClaim(seller, goods, true, amount));
    }

    private void AddTripClaim(Entity actor, TripClaim claim)
    {
        if (!tripsByActor.TryGetValue(actor, out var claims))
        {
            claims = spareTripLists.Count > 0 ? spareTripLists.Pop() : new List<TripClaim>();
            tripsByActor.Add(actor, claims);
        }
        claims.Add(claim);
    }

    private void ClearTripClaims()
    {
        foreach (var claims in tripsByActor.Values)
        {
            claims.Clear();
            spareTripLists.Push(claims);
        }
        tripsByActor.Clear();
    }

    internal long Capacity(Entity actor) => Capacity(Manager, actor);

    internal static long Capacity(EntityManager manager, Entity actor)
    {
        if (!manager.HasComponent<PrefabRef>(actor))
            return 0;
        var prefab = manager.GetComponentData<PrefabRef>(actor).m_Prefab;
        if (!manager.HasComponent<StorageLimitData>(prefab))
            return 0;
        var limit = manager.GetComponentData<StorageLimitData>(prefab);
        if (manager.HasBuffer<InstalledUpgrade>(actor))
            UpgradeUtils.CombineStats(manager, ref limit, manager.GetBuffer<InstalledUpgrade>(actor, true));

        // Cargo stations can rent their own entity. Their prefab limit is already
        // for the whole terminal, including the upgrades added above.
        if (manager.HasComponent<CargoTransportStation>(actor) ||
            !manager.HasComponent<StorageCompany>(actor) || !manager.HasComponent<PropertyRenter>(actor))
            return Math.Max(0, limit.m_Limit);
        var property = manager.GetComponentData<PropertyRenter>(actor).m_Property;
        if (!manager.Exists(property) || !manager.HasComponent<PrefabRef>(property))
            return 0;
        var buildingPrefab = manager.GetComponentData<PrefabRef>(property).m_Prefab;
        var level = manager.HasComponent<SpawnableBuildingData>(buildingPrefab)
            ? manager.GetComponentData<SpawnableBuildingData>(buildingPrefab)
            : new SpawnableBuildingData { m_Level = 1 };
        var building = manager.HasComponent<BuildingData>(buildingPrefab)
            ? manager.GetComponentData<BuildingData>(buildingPrefab)
            : new BuildingData { m_LotSize = new int2(1, 1) };
        return Math.Max(0, limit.GetAdjustedLimitForWarehouse(level, building));
    }

    private static void Add<TKey>(Dictionary<TKey, long> map, TKey key, long amount) =>
        map[key] = map.GetValueOrDefault(key) + amount;

    private static void Deduct<TKey>(Dictionary<TKey, long> map, TKey key, long amount)
    {
        if (map.TryGetValue(key, out long before))
            map[key] = Math.Max(0, before - amount);
    }
}

internal static partial class BriarRuntime
{
    internal static PolicyRule VolumeRule(Entity property, Resource goods)
    {
        if (!ManagesTradeResource(goods) || !Roles.TryGetValue(property, out string role) ||
            !(UiRegistration.Options?.AppliesTo(role) ?? true))
            return null;
        EvaluatedRules.TryGetValue((property, goods), out var exact);
        if (exact != null && (exact.StockConfigured || exact.NativeStock is { Valid: true }))
            return exact;
        if (role is ("Cargo" or "Warehouse") && DiagnosticStages.StockRefillEnabled &&
            ScheduledStorageVolume(property, goods) is { } inherited)
            return inherited;
        if (exact is { InheritStock: false } || !EvaluatedRules.TryGetValue((property, Resource.NoResource), out var fallback) ||
            !(fallback.StockConfigured || fallback.NativeStock is { Valid: true }))
            return null;
        return fallback.RootGoods is not { Length: > 0 } scope || Array.IndexOf(scope, goods.ToString()) >= 0
            ? fallback : null;
    }
}
