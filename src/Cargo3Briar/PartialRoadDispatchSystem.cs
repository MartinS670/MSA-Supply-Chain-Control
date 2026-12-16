using System;
using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Vehicles;
using Unity.Entities;
using DeliveryTruck = Game.Vehicles.DeliveryTruck;
using OutsideConnection = Game.Objects.OutsideConnection;
using StorageCompany = Game.Companies.StorageCompany;
using Purpose = Colossal.Serialization.Entities.Purpose;
using TripNeeded = Game.Citizens.TripNeeded;
using TripPurpose = Game.Citizens.Purpose;

namespace Cargo3.Briar;

public abstract partial class RoadDispatchBeforeSpawner : GameSystemBase
{
    private const int OwnersPerUpdate = 16;
    private const int RowsPerOwner = 64;
    private const int CandidateProbesPerUpdate = 32;
    private const int MaxPairBufferLength = 512;
    private const int TripsPerUpdate = 8;
    private readonly Dictionary<Entity, Resource> managed = new();
    private readonly List<Entity> owners = new();
    private readonly Dictionary<Entity, int> rowOffsets = new();
    private readonly HashSet<Entity> dispatchedSources = new();
    private VehicleCapacitySystem vehicles;
    private RoadDepartureConfirmationSystem departures;
    private GameSystemBase spawner, competingSpawner;
    private Func<bool> spawningDisabled;
    private (int Policy, int Options) revision;
    private int ownerCursor;
    private int updateCount;
    private bool loaded, faulted, configured;
    private bool tradeEnabled, stockEnabled;

    protected override void OnCreate()
    {
        base.OnCreate();
        vehicles = World.GetOrCreateSystemManaged<VehicleCapacitySystem>();
        departures = World.GetOrCreateSystemManaged<RoadDepartureConfirmationSystem>();
    }

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        loaded = false;
        faulted = configured = false;
        ownerCursor = 0;
        updateCount = 0;
        BindSpawner(null, null, null);
        managed.Clear();
        owners.Clear();
        rowOffsets.Clear();
        NativeRoadReceiptHook.ResetCity();
        base.OnGamePreload(purpose, mode);
    }

    protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
    {
        base.OnGameLoadingComplete(purpose, mode);
        loaded = mode == GameMode.Game;
    }

    // UpdateBefore of the same interval shares the native spawner offset.
    // Enqueue the first trip immediately before that job. The storage timing
    // guard also leaves time for end-frame playback before reconciliation.
    public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

    internal void BindSpawner(GameSystemBase target, GameSystemBase competing, Func<bool> debugDisabled)
    {
        spawner = target;
        competingSpawner = competing;
        spawningDisabled = debugDisabled;
        // A dynamically attached RPF companion may be created after the
        // current game's system-load callbacks have already been collected.
        loaded = target != null;
        if (target != null && NativeRoadReceiptHook.Ready && NativeStorageModeHook.Ready && BriarRuntime.IsReady)
            RefreshOwners();
    }

    protected override void OnUpdate()
    {
        if (!loaded || faulted || !departures.CanPrepare || !NativeRoadReceiptHook.Ready || !NativeStorageModeHook.Ready || !BriarRuntime.IsReady ||
            spawner is not { Enabled: true } || competingSpawner is { Enabled: true } || spawningDisabled() ||
            !NativeStorageModeHook.CanStartPartialRoadDispatch() ||
            (updateCount++ & 3) != 0)
            return;
        try
        {
            RefreshOwners();
            if (owners.Count > 0)
                DispatchFromManagedReservations();
        }
        catch (Exception error)
        {
            faulted = true;
            DiagnosticStages.Mark("ROAD_PARTIAL_DISPATCH_FAULT", error.GetBaseException().Message);
            Mod.Log.Error($"Cargo 3 partial road dispatch stopped until the next load: {error}");
        }
    }

    private void RefreshOwners()
    {
        var current = BriarRuntime.TradePolicyVersion;
        bool trade = DiagnosticStages.TradeGateEnabled;
        bool stock = DiagnosticStages.SavedStockOrdersEnabled;
        if (configured && current == revision && trade == tradeEnabled && stock == stockEnabled)
            return;
        configured = true;
        revision = current;
        tradeEnabled = trade;
        stockEnabled = stock;
        managed.Clear();
        owners.Clear();
        rowOffsets.Clear();
        ownerCursor = 0;
        BriarRuntime.CollectPartialRoadOwners(managed, trade, stock);
        foreach (var property in managed.Keys)
            owners.Add(property);
        foreach (var owner in managed)
        {
            NativeRoadReceiptHook.Track(owner.Key, owner.Value);
            var actor = UiActors.Company(EntityManager, owner.Key);
            if (actor != Entity.Null)
                NativeRoadReceiptHook.Track(actor, owner.Value);
        }
    }

    private void DispatchFromManagedReservations()
    {
        var manager = EntityManager;
        var budget = NativeBookingAcceptance.For(World);
        VehicleRead vehicleRead = default;
        int dispatched = 0;
        int probes = 0;
        dispatchedSources.Clear();
        for (int i = 0; i < Math.Min(OwnersPerUpdate, owners.Count) && dispatched < TripsPerUpdate &&
            probes < CandidateProbesPerUpdate && departures.CanPrepare; i++)
        {
            var property = owners[ownerCursor];
            ownerCursor = (ownerCursor + 1) % owners.Count;
            if (!UiActors.Exists(manager, property))
                continue;
            var actor = manager.HasComponent<StorageCompany>(property) ? property : UiActors.Company(manager, property);
            if (!IsLocalStorage(manager, actor))
                continue;

            // A managed receiver may be the only endpoint with a policy.
            // Its incoming buffer leads directly to the supplying storage.
            var rows = manager.GetBuffer<StorageTransferRequest>(actor, true);
            int length = rows.Length;
            if (length == 0)
                continue;
            int offset = rowOffsets.GetValueOrDefault(property) % length;
            for (int visited = 0; visited < Math.Min(RowsPerOwner, length) && dispatched < TripsPerUpdate &&
                probes < CandidateProbesPerUpdate && departures.CanPrepare; visited++)
            {
                var row = rows[offset];
                offset = (offset + 1) % length;
                if (row.m_Amount <= 0 || (managed[property] & row.m_Resource) == 0 || row.m_Target == actor)
                    continue;

                bool inbound = row.m_Flags == (StorageTransferFlags.Car | StorageTransferFlags.Incoming);
                if (row.m_Flags != StorageTransferFlags.Car && !inbound)
                    continue;
                var from = inbound ? row.m_Target : actor;
                var to = inbound ? actor : row.m_Target;
                // Visit the directed row once if both properties are governed.
                if (inbound && (managed.GetValueOrDefault(UiActors.Property(manager, from)) & row.m_Resource) != 0)
                    continue;

                if (dispatchedSources.Contains(from) || departures.HasPending(from, to))
                    continue;
                probes++;
                if (!TryDispatch(from, to, actor, row.m_Resource, budget, ref vehicleRead))
                    continue;
                dispatched++;
                dispatchedSources.Add(from);
                // Native dispatch gives one new trip per supplier per update.
                // A trip was just added, so reacquire a candidate on a later pass.
                break;
            }
            rowOffsets[property] = offset;
        }
        if (dispatched > 0)
        {
            budget.RefreshPhysicalStock();
            DiagnosticStages.Mark("ROAD_PARTIAL_DISPATCH_ACTIVE");
        }
    }

    private bool TryDispatch(Entity from, Entity to, Entity managedActor, Resource goods, BookingBudget budget,
        ref VehicleRead vehicles)
    {
        var manager = EntityManager;
        if (!IsLocalStorage(manager, from) || !IsLocalStorage(manager, to) ||
            !manager.HasComponent<PropertyRenter>(to) || !manager.HasComponent<PrefabRef>(to) ||
            manager.HasComponent<Game.Simulation.ServiceRequest>(to) ||
            !manager.HasBuffer<Resources>(from) || !manager.HasBuffer<TripNeeded>(from) ||
            !manager.HasBuffer<OwnedVehicle>(from) || !manager.HasComponent<PrefabRef>(from))
            return false;

        // The native CompanyJob services only the first trip and clears the
        // queue if its effective truck allowance is zero. Start only when this
        // exact payload is the next one it can spawn.
        if (manager.GetBuffer<TripNeeded>(from, true).Length != 0)
            return false;
        var source = manager.HasComponent<PropertyRenter>(from)
            ? manager.GetComponentData<PropertyRenter>(from).m_Property : from;
        if (!UiActors.Exists(manager, source) || !manager.HasComponent<Transform>(source))
            return false;

        var outgoing = manager.GetBuffer<StorageTransferRequest>(from, true);
        int outgoingIndex = FindBooking(outgoing, to, goods, StorageTransferFlags.Car);
        if (outgoingIndex < 0)
            return false;
        var accepted = outgoing[outgoingIndex];
        var incoming = manager.GetBuffer<StorageTransferRequest>(to, true);
        int incomingIndex = FindBooking(incoming, from, goods, StorageTransferFlags.Car | StorageTransferFlags.Incoming);
        if (incomingIndex < 0 || incoming[incomingIndex].m_Amount < accepted.m_Amount)
            return false;

        var stock = manager.GetBuffer<Resources>(from, true);
        int amount = EconomyUtils.GetResources(goods, stock);
        if (amount <= 0)
            return false;
        PrepareVehicleRead(ref vehicles);
        var prefab = manager.GetComponentData<PrefabRef>(from).m_Prefab;
        if (vehicles.TransportCompanies.HasComponent(prefab) &&
            VehicleUtils.GetTransportCompanyAvailableVehicles(from, ref vehicles.Efficiencies, ref vehicles.Prefabs,
                ref vehicles.TransportCompanies, ref vehicles.Upgrades) <= manager.GetBuffer<OwnedVehicle>(from, true).Length)
            return false;
        int loadedPurchases = VehicleUtils.GetAllBuyingResourcesTrucks(from, goods,
            ref vehicles.Trucks, ref vehicles.Guests, ref vehicles.Layouts);
        if (loadedPurchases < 0 || amount <= loadedPurchases || amount - (long)loadedPurchases >= accepted.m_Amount)
            return false;
        if (!budget.TryQueuedCompanyPickups(from, goods, out long queuedPurchases))
            return false;
        long buying = loadedPurchases + queuedPurchases;
        vehicles.Capacities.GetCapacityRange(goods, out _, out int maxTruck);
        if (!PartialRoadDispatchRules.TryPlan(accepted.m_Amount, amount, buying, maxTruck,
                incoming[incomingIndex].m_Amount, out int send, out int released, out _) ||
            !departures.CanRequest(to, goods, released))
            return false;
        var probeRandom = new Unity.Mathematics.Random(1);
        if (!vehicles.Capacities.TrySelectItem(ref probeRandom, goods, send, out _))
            return false;

        NativeRoadReceiptHook.Track(managedActor, goods);
        NativeRoadReceiptHook.Track(from, goods);
        NativeRoadReceiptHook.Track(to, goods);
        departures.CaptureBaseline();
        int booked = accepted.m_Amount;
        var writableTrips = manager.GetBuffer<TripNeeded>(from);
        var writableStock = manager.GetBuffer<Resources>(from);
        var writableOutgoing = manager.GetBuffer<StorageTransferRequest>(from);
        writableTrips.EnsureCapacity(writableTrips.Length + 1);
        writableTrips.Add(new TripNeeded
        {
            m_TargetAgent = to, m_Resource = goods, m_Purpose = TripPurpose.StorageTransfer, m_Data = send, m_Priority = 128
        });
        EconomyUtils.AddResources(goods, -send, writableStock);
        accepted.m_Amount -= send;
        writableOutgoing[outgoingIndex] = accepted;
        departures.Prepare(from, to, goods, booked, send);
        return true;
    }

    internal static bool IsLocalStorage(EntityManager manager, Entity entity) =>
        UiActors.Exists(manager, entity) && manager.HasComponent<StorageCompany>(entity) &&
        !manager.HasComponent<OutsideConnection>(entity) && manager.HasBuffer<StorageTransferRequest>(entity);

    internal static int FindBooking(DynamicBuffer<StorageTransferRequest> rows, Entity from, Resource goods, StorageTransferFlags flags)
    {
        if (rows.Length > MaxPairBufferLength)
            return -1;
        int match = -1;
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row.m_Target != from || row.m_Resource != goods || row.m_Flags != flags)
                continue;
            if (match >= 0 || row.m_Amount <= 0)
                return -1;
            match = i;
        }
        return match;
    }

    private struct VehicleRead
    {
        internal bool Ready;
        internal ComponentLookup<DeliveryTruck> Trucks;
        internal BufferLookup<GuestVehicle> Guests;
        internal BufferLookup<LayoutElement> Layouts;
        internal BufferLookup<Efficiency> Efficiencies;
        internal ComponentLookup<PrefabRef> Prefabs;
        internal ComponentLookup<TransportCompanyData> TransportCompanies;
        internal BufferLookup<InstalledUpgrade> Upgrades;
        internal DeliveryTruckSelectData Capacities;
    }

    private void PrepareVehicleRead(ref VehicleRead read)
    {
        if (read.Ready)
            return;
        var manager = EntityManager;
        manager.CompleteDependencyBeforeRO<DeliveryTruck>();
        manager.CompleteDependencyBeforeRO<GuestVehicle>();
        manager.CompleteDependencyBeforeRO<LayoutElement>();
        manager.CompleteDependencyBeforeRO<Efficiency>();
        manager.CompleteDependencyBeforeRO<PrefabRef>();
        manager.CompleteDependencyBeforeRO<TransportCompanyData>();
        manager.CompleteDependencyBeforeRO<InstalledUpgrade>();
        read.Trucks = GetComponentLookup<DeliveryTruck>(true);
        read.Guests = GetBufferLookup<GuestVehicle>(true);
        read.Layouts = GetBufferLookup<LayoutElement>(true);
        read.Efficiencies = GetBufferLookup<Efficiency>(true);
        read.Prefabs = GetComponentLookup<PrefabRef>(true);
        read.TransportCompanies = GetComponentLookup<TransportCompanyData>(true);
        read.Upgrades = GetBufferLookup<InstalledUpgrade>(true);
        read.Capacities = vehicles.GetDeliveryTruckSelectData();
        read.Ready = true;
    }
}

public sealed partial class PartialRoadDispatchSystem : RoadDispatchBeforeSpawner { }

[DisableAutoCreation]
public sealed partial class RpfPartialRoadDispatchSystem : RoadDispatchBeforeSpawner
{
    internal bool Registered { get; set; }
}

internal static partial class BriarRuntime
{
    private static Resource GetPartialRoadGoods()
    {
        Resource goods = Resource.NoResource;
        foreach (var resource in StorageGoods)
            goods |= resource;
        return goods;
    }

    internal static void CollectPartialRoadOwners(Dictionary<Entity, Resource> managed, bool trade, bool stock)
    {
        var options = UiRegistration.Options;
        Resource roadGoods = GetPartialRoadGoods();
        foreach (var pair in EvaluatedRules)
        {
            var (owner, resource) = pair.Key;
            var rule = pair.Value;
            if (!Roles.TryGetValue(owner, out var role) || role is not ("Cargo" or "Warehouse") ||
                options?.AppliesTo(role) == false)
                continue;
            bool tradePolicy = trade && (rule.HasBuyFilter || rule.HasSellFilter);
            bool stockPolicy = stock && options?.StockFor(role).Mode == StockOrderSource.SavedRules &&
                ResolveScheduledStock(rule)?.NativeStock is { Valid: true };
            if (!tradePolicy && !stockPolicy)
                continue;

            Resource goods = resource == Resource.NoResource ? roadGoods : resource & roadGoods;
            if (resource == Resource.NoResource && !tradePolicy && rule.RootGoods is { Length: > 0 } selected)
            {
                goods = Resource.NoResource;
                foreach (string name in selected)
                    if (TryGoods(name, out var item))
                        goods |= item & roadGoods;
            }
            if (goods != Resource.NoResource)
                managed[owner] = managed.GetValueOrDefault(owner) | goods;
        }
    }
}
