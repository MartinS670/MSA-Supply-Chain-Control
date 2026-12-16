using System;
using System.Collections.Generic;
using SerializationPurpose = Colossal.Serialization.Entities.Purpose;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using ExtractorCompany = Game.Companies.ExtractorCompany;

namespace Cargo3.Briar;

public sealed partial class NativeExtractorRelease : GameSystemBase
{
    private EntityQuery extractors;
    private VehicleCapacitySystem vehicles;
    private readonly List<(Entity Actor, ResourceExporter Order)> pending = new(16);
    private bool faulted;

    protected override void OnCreate()
    {
        base.OnCreate();
        vehicles = World.GetOrCreateSystemManaged<VehicleCapacitySystem>();
        extractors = GetEntityQuery(new EntityQueryDesc
        {
            All = new[]
            {
                ComponentType.ReadOnly<ExtractorCompany>(), ComponentType.ReadOnly<PropertyRenter>(),
                ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Resources>(),
                ComponentType.ReadOnly<TaxPayer>(), ComponentType.ReadOnly<TripNeeded>()
            },
            None = new[]
            {
                ComponentType.ReadOnly<ResourceBuyer>(), ComponentType.ReadOnly<ResourceExporter>(),
                ComponentType.ReadOnly<StorageTransfer>(), ComponentType.ReadOnly<PathInformation>(),
                ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>()
            }
        });
    }

    protected override void OnGamePreload(SerializationPurpose purpose, GameMode mode)
    {
        faulted = false;
        pending.Clear();
        base.OnGamePreload(purpose, mode);
    }

    public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

    protected override void OnUpdate()
    {
        var settings = BriarRuntime.ProducerOrders;
        if (faulted || !BriarRuntime.IsReady || !DiagnosticStages.StockRefillEnabled ||
            UiRegistration.Options?.AppliesTo("Extractor") != true ||
            settings == null || settings.ExtractorThreshold is < 25 or >= 75 || settings.ExtractorMinimum < 1 ||
            extractors.IsEmptyIgnoreFilter)
            return;

        long started = NativeEngineTiming.Begin();
        try
        {
            Release(settings);
        }
        catch (Exception error)
        {
            faulted = true;
            DiagnosticStages.Mark("EXTRACTOR_RELEASE_FAULT", $"{error.GetType().Name}: {error.Message}");
            Mod.Log.Error($"Cargo 3 extractor release stopped until the next load: {error}");
        }
        finally
        {
            NativeEngineTiming.RecordProduction(started);
        }
    }

    private void Release(ProducerOrderSettings settings)
    {
        var manager = EntityManager;
        var trucks = vehicles.GetDeliveryTruckSelectData();
        var prefabs = GetComponentLookup<PrefabRef>(true);
        var limits = GetComponentLookup<StorageLimitData>(true);
        var upgrades = GetBufferLookup<InstalledUpgrade>(true);
        pending.Clear();
        using var actors = extractors.ToEntityArray(Allocator.Temp);
        foreach (var actor in actors)
        {
            if (HasTradeTrip(manager.GetBuffer<TripNeeded>(actor, true)))
                continue;
            var property = manager.GetComponentData<PropertyRenter>(actor).m_Property;
            if (!UiActors.Exists(manager, property) || !manager.HasComponent<Attached>(property))
                continue;
            var prefab = manager.GetComponentData<PrefabRef>(actor).m_Prefab;
            if (!manager.HasComponent<StorageLimitData>(prefab) || !manager.HasComponent<IndustrialProcessData>(prefab))
                continue;
            var goods = manager.GetComponentData<IndustrialProcessData>(prefab).m_Output.m_Resource;
            if (goods == Resource.NoResource || !BriarRuntime.ManagesTradeResource(goods) ||
                BriarRuntime.CandidateRule(property, goods, false)?.RejectsAll == true)
                continue;
            long capacity = manager.GetComponentData<StorageLimitData>(prefab).m_Limit;
            var area = manager.GetComponentData<Attached>(property).m_Parent;
            if (area != Entity.Null && manager.HasBuffer<InstalledUpgrade>(area) &&
                UpgradeUtils.TryGetCombinedComponent(area, out StorageLimitData additions, ref prefabs, ref limits, ref upgrades))
                capacity += additions.m_Limit;

            var stocks = manager.GetBuffer<Resources>(actor, true);
            if (capacity - EconomyUtils.GetTotalStorageUsed(stocks) < 100)
                continue;
            trucks.GetCapacityRange(goods, out _, out int truckMaximum);
            int amount = Amount(EconomyUtils.GetResources(goods, stocks), capacity,
                settings.ExtractorThreshold, settings.ExtractorMinimum, truckMaximum);
            if (amount == 0)
                continue;
            pending.Add((actor, new ResourceExporter { m_Resource = goods, m_Amount = amount }));
            if (pending.Count == 16)
                break;
        }
        if (pending.Count == 0)
            return;

        long writing = NativeEngineTiming.Begin();
        try
        {
            foreach (var (actor, order) in pending)
                manager.AddComponentData(actor, order);
        }
        finally
        {
            NativeEngineTiming.RecordStockWrite(writing);
        }
    }

    private static bool HasTradeTrip(DynamicBuffer<TripNeeded> trips)
    {
        foreach (var trip in trips)
            if (trip.m_Purpose == Game.Citizens.Purpose.Exporting)
                return true;
        return false;
    }

    internal static int Amount(long stock, long capacity, int threshold, int minimum, int truckMaximum)
    {
        if (stock <= 0 || capacity <= 0 || capacity > int.MaxValue || threshold is < 25 or >= 75 ||
            minimum < 1 || truckMaximum < 1 || stock > capacity * 3 / 4 || stock * 100 < capacity * threshold)
            return 0;
        long amount = Math.Min(stock, Math.Min(capacity / 2, truckMaximum));
        return amount >= minimum ? (int)amount : 0;
    }
}
