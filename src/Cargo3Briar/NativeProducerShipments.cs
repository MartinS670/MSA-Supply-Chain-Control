using System;
using System.Collections.Generic;
using SerializationPurpose = Colossal.Serialization.Entities.Purpose;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using CommercialCompany = Game.Companies.CommercialCompany;
using ExtractorCompany = Game.Companies.ExtractorCompany;
using ProcessingCompany = Game.Companies.ProcessingCompany;
using StorageCompany = Game.Companies.StorageCompany;

namespace Cargo3.Briar;

public sealed partial class NativeProducerShipments : GameSystemBase
{
    private EntityQuery proposals;
    private SimulationSystem simulation;
    private VehicleCapacitySystem vehicles;
    private ResourceExporterSystem exporter;
    private int cursor;
    private bool faulted;
    private readonly Dictionary<Entity, Observation> output = new();
    private readonly Dictionary<(Entity Actor, Resource Goods), ShipmentSpec> specs = new();
    private readonly List<Entity> hold = new();
    private uint specFrame = uint.MaxValue;

    private readonly struct Observation
    {
        public readonly Resource Goods;
        public readonly int Stock;
        public readonly uint Since;

        internal Observation(Resource goods, int stock, uint since)
        {
            Goods = goods;
            Stock = stock;
            Since = since;
        }
    }

    private readonly struct ShipmentSpec
    {
        public readonly int Minimum;
        public readonly int Maximum;
        public readonly int Capacity;
        public readonly ResourceStack Input1;
        public readonly ResourceStack Input2;

        internal ShipmentSpec(int minimum, int maximum, int capacity, IndustrialProcessData process)
        {
            Minimum = minimum;
            Maximum = maximum;
            Capacity = capacity;
            Input1 = process.m_Input1;
            Input2 = process.m_Input2;
        }
    }

    protected override void OnCreate()
    {
        base.OnCreate();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        vehicles = World.GetOrCreateSystemManaged<VehicleCapacitySystem>();
        exporter = World.GetOrCreateSystemManaged<ResourceExporterSystem>();
        proposals = GetEntityQuery(new EntityQueryDesc
        {
            All = new[]
            {
                ComponentType.ReadOnly<ProcessingCompany>(), ComponentType.ReadWrite<ResourceExporter>(),
                ComponentType.ReadOnly<Resources>(), ComponentType.ReadOnly<PropertyRenter>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<TripNeeded>()
            },
            None = new[]
            {
                ComponentType.ReadOnly<ExtractorCompany>(), ComponentType.ReadOnly<CommercialCompany>(),
                ComponentType.ReadOnly<StorageCompany>(), ComponentType.ReadOnly<Deleted>(),
                ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>(),
                ComponentType.ReadOnly<Prefab>(), ComponentType.ReadOnly<PathInformation>()
            }
        });
    }

    protected override void OnGamePreload(SerializationPurpose purpose, GameMode mode)
    {
        output.Clear();
        specs.Clear();
        specFrame = uint.MaxValue;
        hold.Clear();
        cursor = 0;
        faulted = false;
        base.OnGamePreload(purpose, mode);
    }

    public override int GetUpdateInterval(SystemUpdatePhase phase) =>
        exporter?.GetUpdateInterval(phase) ?? 16;

    protected override void OnUpdate()
    {
        var settings = BriarRuntime.ProducerOrders;
        if (faulted || !BriarRuntime.IsReady || !DiagnosticStages.StockRefillEnabled || settings == null ||
            settings.IndustryShipmentWaitMinutes is < 5 or > 240 ||
            !settings.IndustryLargeLoads && !settings.SignatureLargeLoads || proposals.IsEmptyIgnoreFilter)
            return;
        long started = NativeEngineTiming.Begin();
        try
        {
            ShapeShipments(settings);
        }
        catch (Exception error)
        {
            faulted = true;
            DiagnosticStages.Mark("PRODUCER_SHIPMENT_FAULT", $"{error.GetType().Name}: {error.Message}");
            Mod.Log.Error($"Cargo 3 shipment sizing stopped until the next load: {error}");
        }
        finally
        {
            NativeEngineTiming.RecordProduction(started);
        }
    }

    private void ShapeShipments(ProducerOrderSettings settings)
    {
        var manager = EntityManager;
        var budget = NativeBookingAcceptance.For(World);
        uint frame = simulation.frameIndex;
        uint wait = ProducerOrderRules.ShipmentWaitFrames(settings.IndustryShipmentWaitMinutes);
        hold.Clear();
        using var actors = proposals.ToEntityArray(Allocator.Temp);
        if (actors.Length == 0)
            return;
        int count = Math.Min(128, actors.Length);
        int first = cursor % actors.Length;
        cursor = (first + count) % actors.Length;
        for (int i = 0; i < count; i++)
        {
            var actor = actors[(first + i) % actors.Length];
            if (HasDispatch(manager.GetBuffer<TripNeeded>(actor, true)))
                continue;
            var order = manager.GetComponentData<ResourceExporter>(actor);
            var spec = Spec(actor, order.m_Resource, settings, frame);
            if (spec.Minimum == 0)
                continue;
            var stockView = budget.OpeningStock(actor, order.m_Resource);
            int stock = (int)Math.Clamp(stockView.Stock - stockView.Outgoing, 0, int.MaxValue);
            long occupied = stockView.Used + stockView.AllIncoming;
            if (!output.TryGetValue(actor, out var prior) || prior.Goods != order.m_Resource || stock < prior.Stock)
                prior = new Observation(order.m_Resource, stock, frame);
            output[actor] = new Observation(order.m_Resource, stock, prior.Since);
            bool allowSmall = AllowSmall(actor, stock, occupied, spec.Capacity, spec, frame, wait, prior.Since);
            int amount = ProducerOrderRules.OutputAmount(stock, spec.Minimum, allowSmall, spec.Maximum);
            if (amount == 0)
            {
                hold.Add(actor);
                continue;
            }
            if (order.m_Amount != amount)
            {
                order.m_Amount = amount;
                manager.SetComponentData(actor, order);
            }
        }

        if (hold.Count == 0)
            return;
        var actorsToHold = new NativeArray<Entity>(hold.Count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
        for (int i = 0; i < hold.Count; i++)
            actorsToHold[i] = hold[i];
        long writing = NativeEngineTiming.Begin();
        try
        {
            // The query excludes searches that have started. Only unscheduled
            // exporter proposals may be held. The production system can retry.
            manager.RemoveComponent<ResourceExporter>(actorsToHold);
        }
        finally
        {
            actorsToHold.Dispose();
            NativeEngineTiming.RecordStockWrite(writing);
        }
    }

    internal bool HasOutputFloor(Entity actor, Resource goods)
    {
        var settings = BriarRuntime.ProducerOrders;
        return DiagnosticStages.StockRefillEnabled && !faulted && settings != null &&
            (settings.IndustryLargeLoads || settings.SignatureLargeLoads) &&
            Spec(actor, goods, settings, simulation.frameIndex).Minimum != 0;
    }

    internal int RequiredOutputFloor(Entity actor, Resource goods, long stock, long occupied, long capacity)
    {
        var settings = BriarRuntime.ProducerOrders;
        if (settings == null || settings.IndustryShipmentWaitMinutes is < 5 or > 240)
            return 0;
        uint frame = simulation.frameIndex;
        var spec = Spec(actor, goods, settings, frame);
        if (spec.Minimum == 0)
            return 0;
        uint since = output.TryGetValue(actor, out var seen) && seen.Goods == goods && stock >= seen.Stock
            ? seen.Since : frame;
        return AllowSmall(actor, stock, occupied, capacity > 0 ? capacity : spec.Capacity, spec, frame,
            ProducerOrderRules.ShipmentWaitFrames(settings.IndustryShipmentWaitMinutes), since) ? 1 : spec.Minimum;
    }

    private bool AllowSmall(Entity actor, long stock, long occupied, long capacity, ShipmentSpec spec,
        uint frame, uint wait, uint since)
    {
        if (stock <= 0)
            return false;
        if (unchecked(frame - since) >= wait)
            return true;
        if (occupied < capacity * 9 / 10 || !EntityManager.HasBuffer<Resources>(actor))
            return false;
        var stocks = EntityManager.GetBuffer<Resources>(actor, true);
        return !HasInput(stocks, spec.Input1) || !HasInput(stocks, spec.Input2);
    }

    private ShipmentSpec Spec(Entity actor, Resource goods, ProducerOrderSettings settings, uint frame)
    {
        var manager = EntityManager;
        if (actor == Entity.Null || goods == Resource.NoResource || !BriarRuntime.ManagesTradeResource(goods) ||
            !manager.HasComponent<ProcessingCompany>(actor))
            return default;
        if (specFrame != frame)
        {
            specs.Clear();
            specFrame = frame;
        }
        var key = (actor, goods);
        if (specs.TryGetValue(key, out var known))
            return known;
        string role = UiActors.Role(manager, actor);
        bool signature = role == "Signature";
        ShipmentSpec result = default;
        if ((role == "Industry" || signature) && UiRegistration.Options?.AppliesTo(role) == true &&
            (signature ? settings.SignatureLargeLoads : settings.IndustryLargeLoads) &&
            !manager.HasComponent<CommercialCompany>(actor) && !manager.HasComponent<StorageCompany>(actor) &&
            !manager.HasComponent<ExtractorCompany>(actor) && manager.HasComponent<PrefabRef>(actor))
        {
            var prefab = manager.GetComponentData<PrefabRef>(actor).m_Prefab;
            if (manager.HasComponent<StorageLimitData>(prefab) && manager.HasComponent<IndustrialProcessData>(prefab))
            {
                var process = manager.GetComponentData<IndustrialProcessData>(prefab);
                int capacity = manager.GetComponentData<StorageLimitData>(prefab).m_Limit;
                if (process.m_Output.m_Resource == goods && capacity > 0)
                {
                    vehicles.GetDeliveryTruckSelectData().GetCapacityRange(goods, out _, out int maximum);
                    int minimum = ProducerOrderRules.OutputTarget(
                        signature ? settings.SignatureShipmentTon : settings.IndustryShipmentTon,
                        signature ? settings.SignatureFullTruck : settings.IndustryFullTruck, maximum);
                    result = new ShipmentSpec(minimum, maximum, capacity, process);
                }
            }
        }
        specs[key] = result;
        return result;
    }

    private static bool HasInput(DynamicBuffer<Resources> stocks, ResourceStack input) =>
        input.m_Resource == Resource.NoResource ||
        EconomyUtils.GetResources(input.m_Resource, stocks) >= Math.Max(1, input.m_Amount);

    private static bool HasDispatch(DynamicBuffer<TripNeeded> trips)
    {
        foreach (var trip in trips)
            if (trip.m_Purpose == Game.Citizens.Purpose.Exporting)
                return true;
        return false;
    }
}
