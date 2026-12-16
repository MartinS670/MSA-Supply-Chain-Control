using System;
using System.Collections.Generic;
using SerializationPurpose = Colossal.Serialization.Entities.Purpose;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using CommercialCompany = Game.Companies.CommercialCompany;
using DeliveryTruck = Game.Vehicles.DeliveryTruck;
using ExtractorCompany = Game.Companies.ExtractorCompany;
using ProcessingCompany = Game.Companies.ProcessingCompany;
using StorageCompany = Game.Companies.StorageCompany;

namespace Cargo3.Briar;

public sealed partial class NativeProducerInputs : GameSystemBase
{
    private EntityQuery companies;
    private SimulationSystem simulation;
    private VehicleCapacitySystem vehicles;
    private readonly Dictionary<(Entity, Resource), Need> needs = new();
    private readonly Dictionary<Entity, (Resource Goods, int Amount, uint Frame)> own = new();
    private readonly List<Entity> retired = new();
    private readonly Dictionary<Resource, long> incoming = new();
    private readonly List<(Entity Actor, ResourceBuyer Order)> pending = new(4);
    private int cursor;
    private bool signatureLogistics;
    private bool faulted;

    private struct Need
    {
        public int LastStock;
        public int Attempts;
        public uint RetryAt;
        public bool Filling;
    }

    protected override void OnCreate()
    {
        base.OnCreate();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        vehicles = World.GetOrCreateSystemManaged<VehicleCapacitySystem>();
        companies = GetEntityQuery(new EntityQueryDesc
        {
            All = new[]
            {
                ComponentType.ReadOnly<BuyingCompany>(), ComponentType.ReadOnly<PropertyRenter>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Resources>(),
                ComponentType.ReadOnly<TripNeeded>()
            },
            None = new[]
            {
                ComponentType.ReadOnly<StorageCompany>(), ComponentType.ReadOnly<Deleted>(),
                ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>()
            }
        });
    }

    protected override void OnGamePreload(SerializationPurpose purpose, GameMode mode)
    {
        needs.Clear();
        own.Clear();
        retired.Clear();
        cursor = 0;
        signatureLogistics = faulted = false;
        base.OnGamePreload(purpose, mode);
    }

    protected override void OnGameLoadingComplete(SerializationPurpose purpose, GameMode mode)
    {
        base.OnGameLoadingComplete(purpose, mode);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetType("SignatureFix.SignatureFixSystem", throwOnError: false) == null)
                continue;
            signatureLogistics = true;
            DiagnosticStages.Mark("PRODUCER_INPUTS_SIGNATURE_LOGISTICS");
            break;
        }
    }

    public override int GetUpdateInterval(SystemUpdatePhase phase) => 32;

    protected override void OnUpdate()
    {
        var settings = BriarRuntime.ProducerOrders;
        var options = UiRegistration.Options;
        if (faulted || !BriarRuntime.IsReady || !DiagnosticStages.StockRefillEnabled || options == null)
            return;

        bool savedInputs = DiagnosticStages.SavedStockOrdersEnabled && settings != null &&
            (!signatureLogistics && settings.SignatureInputs && options.AppliesTo("Signature") &&
                options.SignatureOrders == StockOrderSource.SavedRules ||
                settings.IndustryInputs && options.AppliesTo("Industry") && options.IndustryOrders == StockOrderSource.SavedRules);
        if (!options.HasCompanyStockOrders(skipSignature: signatureLogistics) && (!savedInputs || simulation.frameIndex % 128 != 0) ||
            companies.IsEmptyIgnoreFilter)
            return;
        long start = NativeEngineTiming.Begin();
        try
        {
            Collect(settings, options, savedInputs);
        }
        catch (Exception error)
        {
            faulted = true;
            DiagnosticStages.Mark("PRODUCER_INPUT_FAULT", $"{error.GetType().Name}: {error.Message}");
            Mod.Log.Error($"Cargo 3 industrial input orders stopped until the next load: {error}");
        }
        finally
        {
            NativeEngineTiming.RecordProduction(start);
        }
    }

    private void Collect(ProducerOrderSettings settings, UiOptions options, bool savedInputs)
    {
        var manager = EntityManager;
        var truckTypes = vehicles.GetDeliveryTruckSelectData();
        ComponentLookup<DeliveryTruck> trucks = default;
        BufferLookup<LayoutElement> layouts = default;
        if (savedInputs)
        {
            trucks = GetComponentLookup<DeliveryTruck>(true);
            layouts = GetBufferLookup<LayoutElement>(true);
            manager.CompleteDependencyBeforeRO<DeliveryTruck>();
            manager.CompleteDependencyBeforeRO<LayoutElement>();
        }
        uint frame = simulation.frameIndex;
        pending.Clear();
        RetireOwn(manager, frame);
        using var actors = companies.ToEntityArray(Allocator.Temp);
        if (actors.Length == 0)
            return;
        int count = Math.Min(192, actors.Length);
        int first = cursor % actors.Length;
        cursor = (first + count) % actors.Length;
        var budget = NativeBookingAcceptance.For(World);
        for (int i = 0; i < count; i++)
        {
            var actor = actors[(first + i) % actors.Length];
            if (manager.HasComponent<ResourceBuyer>(actor) || manager.HasComponent<StorageTransfer>(actor) ||
                manager.HasComponent<PathInformation>(actor))
                continue;
            var property = manager.GetComponentData<PropertyRenter>(actor).m_Property;
            string role = UiActors.Role(manager, actor);
            if (!options.AppliesTo(role) || !UiActors.Exists(manager, property) ||
                !manager.HasComponent<Game.Objects.Transform>(property))
                continue;
            var mode = options.StockFor(role).Mode;
            if (mode == StockOrderSource.Vanilla || HasInputTrip(manager.GetBuffer<TripNeeded>(actor, true)))
                continue;
            if (mode == StockOrderSource.Cargo3 && SupportedBuyer(role))
            {
                CollectPlannedPurchase(manager, budget, truckTypes, actor, property, role, frame);
                if (pending.Count == 32)
                {
                    cursor = (first + i + 1) % actors.Length;
                    break;
                }
                continue;
            }

            bool signature = role == "Signature";
            if (mode != StockOrderSource.SavedRules || !savedInputs || (signature ? signatureLogistics : role != "Industry"))
                continue;
            int start = signature ? settings.SignatureStartPercent : settings.IndustryStartPercent;
            int target = signature ? settings.SignatureTargetPercent : settings.IndustryTargetPercent;
            if (!(signature ? settings.SignatureInputs : settings.IndustryInputs) || start <= 0 || start >= target || target > 100)
                continue;
            var prefab = manager.GetComponentData<PrefabRef>(actor).m_Prefab;
            if (!manager.HasComponent<StorageLimitData>(prefab) || !manager.HasComponent<IndustrialProcessData>(prefab))
                continue;
            var process = manager.GetComponentData<IndustrialProcessData>(prefab);
            int capacity = manager.GetComponentData<StorageLimitData>(prefab).m_Limit;
            if (capacity <= 0)
                continue;
            var stocks = manager.GetBuffer<Resources>(actor, true);
            int used = EconomyUtils.GetTotalStorageUsed(stocks);
            if (used < 0 || used >= capacity)
                continue;

            var goods1 = process.m_Input1.m_Resource;
            var goods2 = process.m_Input2.m_Resource;
            if (goods1 == Resource.NoResource && goods2 == Resource.NoResource)
                continue;
            int weight1 = goods1 == Resource.NoResource ? 0 : Math.Max(1, process.m_Input1.m_Amount);
            int weight2 = goods2 == Resource.NoResource ? 0 : Math.Max(1, process.m_Input2.m_Amount);
            int inputTypes = (weight1 > 0 ? 1 : 0) + (weight2 > 0 ? 1 : 0);
            if (goods1 == goods2)
            {
                weight1 += weight2;
                weight2 = 0;
            }
            long allIncoming = ReadIncoming(manager, actor, ref trucks, ref layouts);
            bool large = signature ? settings.SignatureLargeLoads : settings.IndustryLargeLoads;
            int outputTarget = 0;
            var output = process.m_Output.m_Resource;
            if (large && output != Resource.NoResource)
            {
                truckTypes.GetCapacityRange(output, out _, out int maximum);
                outputTarget = ProducerOrderRules.OutputTarget(
                    signature ? settings.SignatureShipmentTon : settings.IndustryShipmentTon,
                    signature ? settings.SignatureFullTruck : settings.IndustryFullTruck, maximum);
            }
            int shares = inputTypes + (output == Resource.NoResource ? 0 : 1);
            int outputStock = output == Resource.NoResource ? 0 : EconomyUtils.GetResources(output, stocks);
            Resource chosen = Resource.NoResource;
            int amount = 0;
            long chosenProjected = 0;
            int chosenTarget = 0;
            Evaluate(goods1, weight1);
            Evaluate(goods2, weight2);
            if (chosen == Resource.NoResource)
                continue;
            var key = (actor, chosen);
            Need selected = needs[key];
            selected.Attempts = Math.Min(1_000_000, selected.Attempts + 1);
            selected.RetryAt = frame + ProducerOrderRules.InputRetryDelay(selected.Attempts);
            needs[key] = selected;
            pending.Add((actor, new ResourceBuyer
            {
                m_Payer = actor, m_ResourceNeeded = chosen, m_AmountNeeded = amount,
                m_Flags = SetupTargetFlags.Industrial | SetupTargetFlags.Import,
                m_Location = manager.GetComponentData<Game.Objects.Transform>(property).m_Position
            }));
            if (pending.Count == 4)
                break;

            void Evaluate(Resource goods, int weight)
            {
                if (weight <= 0 || !BriarRuntime.ManagesTradeResource(goods) ||
                    !BriarRuntime.ProducerInputPolicy(property, goods, out int? localMinimum,
                    out int? localTarget, out int maximum, out int minimumBatch, out int maximumBatch))
                    return;
                int stock = EconomyUtils.GetResources(goods, stocks);
                if (stock < 0)
                    return;
                incoming.TryGetValue(goods, out long onOrder);
                var local = BriarRuntime.PlanStock(property, goods, role).Local;
                int effectiveTarget = local?.TargetPercent ?? target;
                int nominal = ProducerOrderRules.InputTarget(capacity, inputTypes, shares, effectiveTarget, weight, weight1 + (long)weight2);
                minimumBatch = local?.MinOrderKg is int localOrder ? Math.Max(1, localOrder) : minimumBatch;
                if (!signature || large)
                    nominal = Math.Min(local?.TargetPercent != null ? nominal : localTarget ?? nominal, maximum);
                int reserve = output == Resource.NoResource ? 0 : ProducerOrderRules.ProductionReserve(capacity,
                    outputTarget, inputTypes, minimumBatch, weight1 + (long)weight2, Math.Max(1, process.m_Output.m_Amount));
                int share = output != Resource.NoResource && (!signature || large)
                    ? (int)((capacity - (long)reserve) * weight / (weight1 + (long)weight2)) : int.MaxValue;
                nominal = Math.Min(nominal, share);
                var needKey = (actor, goods);
                needs.TryGetValue(needKey, out var need);
                long projected = stock + onOrder;
                int minimum = local?.MinPercent is int localPercent
                    ? (int)((long)nominal * Math.Min(localPercent, effectiveTarget) / effectiveTarget)
                    : (!signature || large ? localMinimum : null) ?? (int)((long)nominal * Math.Min(start, effectiveTarget) / effectiveTarget);
                if (stock < minimum)
                    need.Filling = true;
                if (projected >= nominal)
                    need.Filling = false;
                bool retry = need.RetryAt == 0 || unchecked((int)(frame - need.RetryAt)) >= 0;
                if (need.LastStock != stock)
                {
                    need.LastStock = stock;
                    need.Attempts = 0;
                    need.RetryAt = frame;
                }
                if (need.Filling || need.Attempts > 0)
                    needs[needKey] = need;
                else
                    needs.Remove(needKey);
                if (!retry || !need.Filling)
                    return;
                truckTypes.GetCapacityRange(goods, out _, out int truckMaximum);
                int batch = Math.Min(maximumBatch, truckMaximum);
                long room = Math.Min(capacity - (long)used - allIncoming, maximum - projected);
                int fit = ProducerOrderRules.InputRoom(room, capacity, used, allIncoming, outputStock, reserve,
                    projected, share, minimumBatch, stock < minimum);
                // When a production input is below its start level, Cargo2
                // can launch one truck even if the nominal top-up is smaller.
                int request = Math.Min(fit, batch);
                if (request < minimumBatch || chosen != Resource.NoResource && projected * chosenTarget >= chosenProjected * nominal)
                    return;
                chosen = goods;
                amount = request;
                chosenProjected = projected;
                chosenTarget = nominal;
            }
        }

        if (pending.Count == 0)
            return;
        long writing = NativeEngineTiming.Begin();
        try
        {
            foreach (var (actor, order) in pending)
            {
                manager.AddComponentData(actor, order);
                own[actor] = (order.m_ResourceNeeded, order.m_AmountNeeded, frame);
            }
        }
        finally
        {
            NativeEngineTiming.RecordStockWrite(writing);
        }
    }

    private static bool SupportedBuyer(string role) =>
        role is "Commercial" or "Office" or "Industry" or "Signature" or "Extractor";

    internal bool ControlsForeignBuy(Entity actor, Entity property, Resource goods, int amount, uint frame)
    {
        var manager = EntityManager;
        if (faulted || signatureLogistics && UiActors.Role(manager, actor) == "Signature" ||
            !manager.HasComponent<BuyingCompany>(actor) || !manager.HasComponent<ResourceBuyer>(actor))
            return false;
        var order = manager.GetComponentData<ResourceBuyer>(actor);
        if (order.m_Payer != actor || order.m_Flags != (SetupTargetFlags.Industrial | SetupTargetFlags.Import) ||
            order.m_ResourceNeeded != goods || order.m_AmountNeeded != amount ||
            !UiActors.MatchesRecipe(manager, property, goods, produces: false) ||
            BookingBudget.Capacity(manager, actor) <= 0)
            return false;
        return !own.TryGetValue(actor, out var previous) || previous.Goods != goods ||
            previous.Amount != amount || unchecked(frame - previous.Frame) >= 4096;
    }

    private void CollectPlannedPurchase(EntityManager manager, BookingBudget budget,
        DeliveryTruckSelectData trucks, Entity actor, Entity property, string role, uint frame)
    {
        if (signatureLogistics && role == "Signature")
            return;
        var prefab = manager.GetComponentData<PrefabRef>(actor).m_Prefab;
        if (!manager.HasComponent<IndustrialProcessData>(prefab))
            return;
        var process = manager.GetComponentData<IndustrialProcessData>(prefab);
        var goods1 = process.m_Input1.m_Resource;
        var goods2 = process.m_Input2.m_Resource;
        var output = process.m_Output.m_Resource;
        int capacity = StockPlan.Level(budget.Capacity(actor), 100);
        if (capacity <= 0)
            return;

        int weight1 = goods1 != Resource.NoResource && budget.IsPhysical(goods1) ? Math.Max(1, process.m_Input1.m_Amount) : 0;
        int weight2 = goods2 != Resource.NoResource && budget.IsPhysical(goods2) ? Math.Max(1, process.m_Input2.m_Amount) : 0;
        if (goods1 == goods2)
        {
            weight1 += weight2;
            weight2 = 0;
        }
        int inputTypes = (weight1 > 0 ? 1 : 0) + (weight2 > 0 ? 1 : 0);
        bool distinctOutput = output != Resource.NoResource && output != goods1 && output != goods2 && budget.IsPhysical(output);
        int shares = inputTypes + (distinctOutput ? 1 : 0);
        var resources = manager.GetBuffer<Resources>(actor, true);
        Resource chosen = Resource.NoResource;
        int request = 0;
        long bestProjected = 0;
        int bestTarget = 0;
        Evaluate(goods1, weight1);
        Evaluate(goods2, weight2);
        if (chosen == Resource.NoResource)
            return;

        var chosenKey = (actor, chosen);
        var selected = needs[chosenKey];
        selected.Attempts = Math.Min(1_000_000, selected.Attempts + 1);
        selected.RetryAt = frame + ProducerOrderRules.InputRetryDelay(selected.Attempts);
        needs[chosenKey] = selected;
        pending.Add((actor, new ResourceBuyer
        {
            m_Payer = actor, m_ResourceNeeded = chosen, m_AmountNeeded = request,
            m_Flags = SetupTargetFlags.Industrial | SetupTargetFlags.Import,
            m_Location = manager.GetComponentData<Game.Objects.Transform>(property).m_Position
        }));

        void Evaluate(Resource goods, int weight)
        {
            if (weight <= 0 || !BriarRuntime.AllowsStockPurchase(property, goods))
                return;
            var plan = BriarRuntime.PlanStock(property, goods, role);
            int allocation = ProducerOrderRules.InputTarget(capacity, inputTypes, shares, 100, weight, weight1 + (long)weight2);
            if (allocation <= 0)
                return;
            int stock = EconomyUtils.GetResources(goods, resources);
            var key = (actor, goods);
            needs.TryGetValue(key, out var need);
            if (stock < 0)
                return;
            // Pledging a local shipment can put the projected stock below the
            // threshold even while the goods are physically still in storage.
            if (!need.Filling && stock >= StockPlan.Level(allocation, plan.MinimumPercent) &&
                (!manager.HasBuffer<StorageTransferRequest>(actor) ||
                    manager.GetBuffer<StorageTransferRequest>(actor, true).Length == 0) &&
                !budget.HasPotentialAdditionalCommitment(actor, goods, incoming: false, outgoing: true))
                return;
            if (need.LastStock != stock)
            {
                need.LastStock = stock;
                need.Attempts = 0;
                need.RetryAt = frame;
            }
            if (need.RetryAt != 0 && unchecked((int)(frame - need.RetryAt)) < 0)
                return;

            var open = budget.OpeningStock(actor, goods, includeStaged: true);
            long room = open.ReceivingRoom(0, capacityRequired: true);
            trucks.GetCapacityRange(goods, out _, out int truckMaximum);
            int amount = plan.Purchase(open.Stock, open.Incoming, open.Outgoing, room, allocation, truckMaximum, ref need.Filling);
            if (need.Filling) needs[key] = need;
            else needs.Remove(key);
            int target = StockPlan.Level(allocation, plan.TargetPercent);
            long projected = Math.Max(0, open.Stock + open.Incoming - open.Outgoing);
            if (amount <= 0 || chosen != Resource.NoResource && projected * bestTarget >= bestProjected * target)
                return;
            chosen = goods;
            request = amount;
            bestProjected = projected;
            bestTarget = target;
        }
    }

    private void RetireOwn(EntityManager manager, uint frame)
    {
        retired.Clear();
        foreach (var entry in own)
            if (unchecked(frame - entry.Value.Frame) >= 4096 || !manager.Exists(entry.Key) ||
                !manager.HasComponent<ResourceBuyer>(entry.Key))
                retired.Add(entry.Key);
        foreach (var actor in retired)
            own.Remove(actor);
    }

    private long ReadIncoming(EntityManager manager, Entity actor, ref ComponentLookup<DeliveryTruck> trucks,
        ref BufferLookup<LayoutElement> layouts)
    {
        incoming.Clear();
        if (!manager.HasBuffer<OwnedVehicle>(actor))
            return 0;
        long total = 0;
        foreach (var owned in manager.GetBuffer<OwnedVehicle>(actor, true))
        {
            var vehicle = owned.m_Vehicle;
            if (!UiActors.Exists(manager, vehicle) || !manager.HasComponent<Owner>(vehicle) ||
                manager.GetComponentData<Owner>(vehicle).m_Owner != actor || !trucks.TryGetComponent(vehicle, out var truck) ||
                (truck.m_State & DeliveryTruckFlags.Buying) == 0 ||
                (truck.m_State & DeliveryTruckFlags.TransactionCancelled) != 0)
                continue;
            if (!layouts.TryGetBuffer(vehicle, out var layout) || layout.Length == 0)
            {
                Count(truck);
                continue;
            }
            foreach (var part in layout)
                if (trucks.TryGetComponent(part.m_Vehicle, out var item))
                    Count(item);
        }
        return total;

        void Count(DeliveryTruck stack)
        {
            if (stack.m_Amount <= 0 || stack.m_Resource == Resource.NoResource)
                return;
            incoming.TryGetValue(stack.m_Resource, out long previous);
            incoming[stack.m_Resource] = previous + stack.m_Amount;
            total += stack.m_Amount;
        }
    }

    private static bool HasInputTrip(DynamicBuffer<TripNeeded> trips)
    {
        foreach (var trip in trips)
            if (trip.m_Purpose is Game.Citizens.Purpose.CompanyShopping or Game.Citizens.Purpose.Shopping)
                return true;
        return false;
    }
}
