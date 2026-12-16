using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Purpose = Colossal.Serialization.Entities.Purpose;
using TripNeeded = Game.Citizens.TripNeeded;
using TripPurpose = Game.Citizens.Purpose;

namespace Cargo3.Briar;

public static class NativeRoadOrderTrace
{
    public static Action<uint, Entity, Entity, Resource, int, int, int, int> Release { get; set; }
}

// The spawner removes the trip before it knows whether a truck can be created.
// EndFrameBarrier applies its creation commands before this system reads the
// actual load. Vehicle references need not have added the truck to OwnedVehicle yet.
public sealed partial class RoadDepartureConfirmationSystem : GameSystemBase, IDefaultSerializable
{
    private const int MaxPendingReopens = 32;
    private const int MaxTruckParts = 4;
    private const uint RetryInterval = 64;
    private const DeliveryTruckFlags LoadedStorage = DeliveryTruckFlags.Loaded | DeliveryTruckFlags.StorageTransfer;
    private readonly Dictionary<Entity, Departure> prepared = new();
    private readonly Dictionary<Entity, int> visibleLoads = new();
    private readonly Dictionary<Entity, Reopen> reopens = new();
    private readonly List<Entity> completed = new();
    private readonly HashSet<Entity> previouslyCreated = new();
    private EntityQuery newTrucks;
    private EndFrameBarrier barrier;
    private SimulationSystem simulation;
    private NativeTradeGate gate;
    private uint nextRetry;
    private bool baselineCaptured, faulted;

    protected override void OnCreate()
    {
        base.OnCreate();
        barrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        newTrucks = GetEntityQuery(ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Owner>(),
            ComponentType.ReadOnly<Target>(), ComponentType.ReadOnly<DeliveryTruck>());
    }

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        prepared.Clear();
        reopens.Clear();
        previouslyCreated.Clear();
        visibleLoads.Clear();
        baselineCaptured = faulted = false;
        nextRetry = 0;
        base.OnGamePreload(purpose, mode);
    }

    internal bool CanPrepare => Enabled && barrier.Enabled && !faulted &&
        prepared.Count + reopens.Count < MaxPendingReopens;

    internal bool HasPending(Entity from, Entity to)
    {
        if (prepared.ContainsKey(from) || reopens.ContainsKey(from))
            return true;
        foreach (var departure in prepared.Values)
            if (departure.To == to)
                return true;
        foreach (var reopen in reopens.Values)
            if (reopen.Departure.To == to)
                return true;
        return false;
    }

    internal bool CanRequest(Entity to, Resource goods, int amount)
    {
        var manager = EntityManager;
        return !manager.HasComponent<StorageTransfer>(to) && !manager.HasComponent<PathInformation>(to) &&
            !manager.HasComponent<ResourceBuyer>(to) && !manager.HasComponent<ResourceExporter>(to) &&
            (gate ??= World.GetExistingSystemManaged<NativeTradeGate>())?
                .CanReopenRoadOrder(to, goods, amount, simulation.frameIndex) == true;
    }

    internal void CaptureBaseline()
    {
        if (baselineCaptured)
            return;
        using var entities = newTrucks.ToEntityArray(Allocator.Temp);
        foreach (var entity in entities)
            previouslyCreated.Add(entity);
        baselineCaptured = true;
    }

    internal void Prepare(Entity from, Entity to, Resource goods, int booked, int planned) =>
        prepared.Add(from, new Departure(from, to, goods, booked, planned));

    public void SetDefaults(Context context) => reopens.Clear();

    public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
    {
        // The outstanding amounts still belong solely to the original native
        // booking. This records which positively confirmed departures need a
        // buyer-slot retry if the game is saved while that slot is occupied.
        writer.Write(reopens.Count);
        foreach (var reopen in reopens.Values)
        {
            var (from, to, goods, booked, _) = reopen.Departure;
            writer.Write(from);
            writer.Write(to);
            writer.Write((ulong)goods);
            writer.Write(booked);
            writer.Write(reopen.Loaded);
        }
    }

    public void Deserialize<TReader>(TReader reader) where TReader : IReader
    {
        reopens.Clear();
        reader.Read(out int count);
        if (count < 0 || count > MaxPendingReopens)
            throw new InvalidOperationException("Invalid count of saved road booking handoffs.");
        for (int i = 0; i < count; i++)
        {
            reader.Read(out Entity from);
            reader.Read(out Entity to);
            reader.Read(out ulong goods);
            reader.Read(out int booked);
            reader.Read(out int loaded);
            if (from != Entity.Null && to != Entity.Null && from != to && goods != 0 && loaded > 0 && loaded < booked)
                reopens.TryAdd(from, new Reopen(new Departure(from, to, (Resource)goods, booked, loaded), loaded));
        }
    }

    protected override void OnUpdate()
    {
        if (faulted || !BriarRuntime.IsReady || !NativeRoadReceiptHook.Ready ||
            prepared.Count == 0 && reopens.Count == 0)
            return;

        try
        {
            uint frame = simulation.frameIndex;
            if (reopens.Count != 0 && unchecked((int)(frame - nextRetry)) >= 0)
                RetryReopens(frame);
            if (prepared.Count == 0 || !barrier.Enabled)
                return;

            try
            {
                ObserveNewLoads();
                foreach (var departure in prepared.Values)
                    Settle(departure, visibleLoads.GetValueOrDefault(departure.From), frame);
            }
            finally
            {
                prepared.Clear();
                previouslyCreated.Clear();
                baselineCaptured = false;
            }
        }
        catch (Exception error)
        {
            faulted = true;
            DiagnosticStages.Mark("ROAD_PARTIAL_REOPEN_FAULT", error.GetBaseException().Message);
            Mod.Log.Error($"Cargo 3 road departure confirmation stopped until the next load: {error}");
        }
    }

    private void ObserveNewLoads()
    {
        var manager = EntityManager;
        manager.CompleteDependencyBeforeRO<Owner>();
        manager.CompleteDependencyBeforeRO<Target>();
        manager.CompleteDependencyBeforeRO<DeliveryTruck>();
        manager.CompleteDependencyBeforeRO<LayoutElement>();
        var owners = GetComponentLookup<Owner>(true);
        var targets = GetComponentLookup<Target>(true);
        var trucks = GetComponentLookup<DeliveryTruck>(true);
        var layouts = GetBufferLookup<LayoutElement>(true);
        visibleLoads.Clear();
        using var entities = newTrucks.ToEntityArray(Allocator.Temp);
        foreach (var entity in entities)
        {
            if (previouslyCreated.Contains(entity) ||
                !prepared.TryGetValue(owners[entity].m_Owner, out var departure) ||
                targets[entity].m_Target != departure.To)
                continue;

            var truck = trucks[entity];
            if ((truck.m_State & (LoadedStorage | DeliveryTruckFlags.Buying)) != LoadedStorage)
                continue;

            long loaded = Freight(truck, departure.Goods);
            if (layouts.TryGetBuffer(entity, out var layout))
            {
                // Native layout includes the lead entity and up to three trailers.
                if (layout.Length > MaxTruckParts)
                    loaded = -1;
                else
                    foreach (var part in layout)
                        if (part.m_Vehicle != entity && trucks.TryGetComponent(part.m_Vehicle, out var trailer))
                            loaded += Freight(trailer, departure.Goods);
            }

            // A second candidate or unknown layout is ambiguous. Preserve
            // the old native booking if we cannot attribute the load.
            if (loaded == 0)
                continue;
            if (loaded < 0 || loaded > departure.Planned || !visibleLoads.TryAdd(departure.From, (int)loaded))
                visibleLoads[departure.From] = -1;
        }
    }

    private static int Freight(DeliveryTruck truck, Resource goods) =>
        truck.m_Resource == goods && (truck.m_State & DeliveryTruckFlags.Loaded) != 0 ? Math.Max(0, truck.m_Amount) : 0;

    private void Settle(Departure departure, int loaded, uint frame)
    {
        var manager = EntityManager;
        var (from, to, goods, booked, planned) = departure;
        if (loaded < 0 || !RoadDispatchBeforeSpawner.IsLocalStorage(manager, from) ||
            !manager.HasBuffer<TripNeeded>(from) || !manager.HasBuffer<Resources>(from))
            return;

        var trips = manager.GetBuffer<TripNeeded>(from);
        int provisionalTrip = -1;
        for (int i = 0; i < trips.Length; i++)
        {
            var trip = trips[i];
            if (trip.m_TargetAgent != to || trip.m_Resource != goods || trip.m_Purpose != TripPurpose.StorageTransfer ||
                trip.m_Data != planned || trip.m_Priority != 128)
                continue;
            if (loaded > 0 || provisionalTrip >= 0)
                return;
            provisionalTrip = i;
        }

        var outgoing = manager.GetBuffer<StorageTransferRequest>(from);
        int outgoingIndex = RoadDispatchBeforeSpawner.FindBooking(outgoing, to, goods, StorageTransferFlags.Car);
        int unused = planned - loaded;
        if (unused > 0)
        {
            // Undo only the provisional debit that never left the sender.
            // If another system already changed the road row, keep its edit.
            var stock = manager.GetBuffer<Resources>(from);
            if ((long)EconomyUtils.GetResources(goods, stock) + unused > int.MaxValue)
                return;
            EconomyUtils.AddResources(goods, unused, stock);
            if (provisionalTrip >= 0)
                trips.RemoveAt(provisionalTrip);
            if (outgoingIndex >= 0)
            {
                var row = outgoing[outgoingIndex];
                if (row.m_Amount == booked - planned)
                {
                    row.m_Amount += unused;
                    outgoing[outgoingIndex] = row;
                }
            }
            NativeBookingAcceptance.For(World).RefreshPhysicalStock();
        }

        if (loaded <= 0)
            return;
        var reopen = new Reopen(departure, loaded);
        if (!TryReopen(reopen, frame))
            reopens.Add(from, reopen);
    }

    private void RetryReopens(uint frame)
    {
        nextRetry = unchecked(frame + RetryInterval);
        completed.Clear();
        foreach (var entry in reopens)
            if (TryReopen(entry.Value, frame))
                completed.Add(entry.Key);
        foreach (var entity in completed)
            reopens.Remove(entity);
    }

    // True also terminates a retry if the underlying booking has changed.
    private bool TryReopen(Reopen reopen, uint frame)
    {
        var manager = EntityManager;
        var (from, to, goods, booked, _) = reopen.Departure;
        if (!RoadDispatchBeforeSpawner.IsLocalStorage(manager, from) || !RoadDispatchBeforeSpawner.IsLocalStorage(manager, to))
            return true;

        var outgoing = manager.GetBuffer<StorageTransferRequest>(from);
        var incoming = manager.GetBuffer<StorageTransferRequest>(to);
        int outIndex = RoadDispatchBeforeSpawner.FindBooking(outgoing, to, goods, StorageTransferFlags.Car);
        int inIndex = RoadDispatchBeforeSpawner.FindBooking(incoming, from, goods,
            StorageTransferFlags.Car | StorageTransferFlags.Incoming);
        if (outIndex < 0 || inIndex < 0 || outgoing[outIndex].m_Amount != booked - reopen.Loaded)
            return true;

        var sourceRow = outgoing[outIndex];
        var receiverRow = incoming[inIndex];
        int released = sourceRow.m_Amount;
        // A prior or newly dispatched truck can reach the receiver during a
        // retry. Its receipt already reduced the incoming row, so subtract
        // only the remaining source reservation from the current amount.
        if (!PartialRoadDispatchRules.TryRelease(released, receiverRow.m_Amount, out int retainedIncoming))
            return true;

        // A newly saved No Buy may replace the policy between departure and
        // a buyer-slot retry. Drop its unshipped reservation without ordering.
        if (DiagnosticStages.TradeGateEnabled &&
            BriarRuntime.HasClosedStoragePurchase(BriarRuntime.Property(to), goods))
        {
            SetRemaining(outgoing, outIndex, sourceRow, incoming, inIndex, receiverRow, retainedIncoming);
            NativeBookingAcceptance.For(World).RefreshPhysicalStock();
            DiagnosticStages.Mark("ROAD_PARTIAL_REOPEN_POLICY_CANCELLED");
            return true;
        }
        if (!CanRequest(to, goods, released))
            return false;

        // Structural changes invalidate every buffer handle. Reserve the
        // game's request slot, then reacquire both buffers before publication.
        if (!manager.AddComponentData(to, new StorageTransfer { m_Resource = goods, m_Amount = -released }))
            return false;
        bool committed = false;
        try
        {
            if (!gate.TrackRoadReopen(to, goods, released, frame))
                return false;

            outgoing = manager.GetBuffer<StorageTransferRequest>(from);
            incoming = manager.GetBuffer<StorageTransferRequest>(to);
            SetRemaining(outgoing, outIndex, sourceRow, incoming, inIndex, receiverRow, retainedIncoming);
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                gate.AbortRejectedOrder(to, goods);
                manager.RemoveComponent<StorageTransfer>(to);
            }
        }
        NativeBookingAcceptance.For(World).RefreshPhysicalStock();
        DiagnosticStages.Mark("ROAD_PARTIAL_REOPEN_ACTIVE");
        Report(frame, from, to, goods, booked, reopen.Loaded, released, retainedIncoming);
        return true;
    }

    private static void SetRemaining(DynamicBuffer<StorageTransferRequest> outgoing, int outIndex,
        StorageTransferRequest source, DynamicBuffer<StorageTransferRequest> incoming, int inIndex,
        StorageTransferRequest receiver, int retainedIncoming)
    {
        var cleared = source;
        cleared.m_Amount = 0;
        var retained = receiver;
        retained.m_Amount = retainedIncoming;
        outgoing[outIndex] = cleared;
        try
        {
            incoming[inIndex] = retained;
        }
        catch
        {
            outgoing[outIndex] = source;
            throw;
        }
    }

    private static void Report(uint frame, Entity from, Entity to, Resource goods, int booked, int loaded,
        int released, int retainedIncoming)
    {
        try
        {
            NativeRoadOrderTrace.Release?.Invoke(frame, from, to, goods, booked, loaded, released, retainedIncoming);
        }
        catch (Exception error)
        {
            NativeRoadOrderTrace.Release = null;
            Mod.Log.Warn($"Cargo 3 road-order measurement was disconnected: {error.GetBaseException().Message}");
        }
    }

    private readonly record struct Departure(Entity From, Entity To, Resource Goods, int Booked, int Planned);
    private readonly record struct Reopen(Departure Departure, int Loaded);
}
