using System;
using System.Collections.Generic;
using System.Reflection;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Mathf = UnityEngine.Mathf;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using TransportStation = Game.Buildings.TransportStation;
using StorageCompany = Game.Companies.StorageCompany;
using ProcessingCompany = Game.Companies.ProcessingCompany;
using OutsideConnection = Game.Objects.OutsideConnection;

namespace Cargo3.Briar;

internal sealed class NativePartialStorageCandidates
{
    private static readonly FieldInfo SeekerField = typeof(PathfindSetupSystem).GetField(
        "m_TargetSeekerData", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static bool Verified => SeekerField?.FieldType == typeof(PathfindTargetSeekerData);

    private readonly EntityManager manager;
    private readonly GameSystemBase system;
    private readonly PathfindSetupSystem setup;
    private readonly BookingBudget budget;
    private readonly EntityQuery localStorage;
    private readonly HashSet<Entity> present = new();
    private readonly List<StorageSite> sites = new();
    private readonly Dictionary<(Entity, Resource), long> netStock = new();
    private readonly Dictionary<Entity, (Resource Goods, int OriginalAmount, int SignedAmount,
        Dictionary<Entity, int> Limits)> restored = new();
    private readonly List<Entity> expiredOrders = new();
    private PathfindTargetSeekerData seekerData;
    private bool indexed;

    private readonly struct StorageSite
    {
        internal readonly Entity Actor;
        internal readonly bool Cargo, CargoStop;
        internal readonly Resource Goods;
        internal readonly int PerGoodsCapacity;
        internal readonly float QueueCost;

        internal StorageSite(Entity actor, bool cargo, bool cargoStop, Resource goods, int perGoodsCapacity,
            float queueCost) => (Actor, Cargo, CargoStop, Goods, PerGoodsCapacity, QueueCost) =
                (actor, cargo, cargoStop, goods, perGoodsCapacity, queueCost);
    }

    private struct TargetRows : IPathfindTargetBuffer
    {
        internal NativeList<PathTarget> Rows;
        public void Enqueue(PathTarget row) => Rows.Add(row);
    }

    internal NativePartialStorageCandidates(GameSystemBase system, EntityManager manager, PathfindSetupSystem setup,
        BookingBudget budget)
    {
        this.system = system;
        this.manager = manager;
        this.setup = setup;
        this.budget = budget;
        localStorage = manager.CreateEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<StorageCompany>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<Resources>(), ComponentType.ReadOnly<TradeCost>(),
                ComponentType.ReadOnly<StorageTransferRequest>() },
            None = new[] { ComponentType.ReadOnly<OutsideConnection>(), ComponentType.ReadOnly<ProcessingCompany>(),
                ComponentType.ReadOnly<Deleted>(),
                ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>() }
        });
    }

    internal void BeginBatch()
    {
        indexed = false;
        netStock.Clear();
    }

    internal void Clear()
    {
        restored.Clear();
        sites.Clear();
        BeginBatch();
    }

    internal void Dispose()
    {
        Clear();
        localStorage.Dispose();
    }

    internal void Forget(Entity actor) => restored.Remove(actor);

    internal void LimitWinningPath(Entity actor, Entity partner, Resource goods, int signedAmount)
    {
        if (!restored.TryGetValue(actor, out var order) || order.Goods != goods || order.SignedAmount != signedAmount)
            return;
        if (!order.Limits.TryGetValue(partner, out int limit))
        {
            Forget(actor);
            return;
        }

        // The native save includes both the resolved path and its transfer. Carry
        // the cap in that transfer before making the path visible to checkout.
        var request = manager.GetComponentData<StorageTransfer>(actor);
        request.m_Amount = signedAmount < 0 ? -limit : limit;
        manager.SetComponentData(actor, request);
        order.SignedAmount = request.m_Amount;
        restored[actor] = order;
    }

    internal int TakeLimit(Entity actor, Entity partner, Resource goods, int signedAmount, out int originalAmount)
    {
        originalAmount = signedAmount;
        if (!restored.TryGetValue(actor, out var order) || order.Goods != goods || order.SignedAmount != signedAmount ||
            order.SignedAmount == order.OriginalAmount || !order.Limits.TryGetValue(partner, out int limit))
            return 0;
        restored.Remove(actor);
        originalAmount = order.OriginalAmount;
        return limit;
    }

    internal bool Add(ref PathfindSetupSystem.SetupListItem item, Entity owner, bool buying, int requested,
        Func<Entity, bool> permits)
    {
        if (requested <= StoragePartialVolume.MinimumQuantity)
            return false;
        if (!indexed)
            Index();

        var target = item.m_Target;
        var goods = target.m_Resource;
        var buffer = item.m_Buffer;
        bool cargoOwner = manager.HasComponent<CargoTransportStation>(owner);
        long ownerStock = Mathf.RoundToInt(target.m_Value2 * target.m_Value3);
        present.Clear();
        for (int i = 0; i < buffer.Length; i++)
            present.Add(buffer[i].m_Target);

        using var rows = new NativeList<PathTarget>(Allocator.Temp);
        Dictionary<Entity, int> limits = null;
        var seeker = new PathfindTargetSeeker<TargetRows>(seekerData, item.m_Parameters, target,
            new TargetRows { Rows = rows }, item.m_RandomSeed, item.m_ActionStart);
        foreach (var site in sites)
        {
            if (site.Actor == owner || (site.Goods & goods) == 0 || (!cargoOwner && site.CargoStop) ||
                present.Contains(site.Actor))
                continue;

            long nativeLimit = StoragePartialVolume.NativeLimit(site.Cargo, buying, requested,
                site.PerGoodsCapacity, NetStock(site.Actor, goods), target.m_Value3, ownerStock);
            if (nativeLimit < StoragePartialVolume.MinimumQuantity || nativeLimit >= requested || !permits(site.Actor))
                continue;

            var seller = buying ? site.Actor : owner;
            var buyer = buying ? owner : site.Actor;
            int bookable = budget.Limit(seller, buyer, goods, (int)nativeLimit, stage: false, buying,
                out _, requirePhysicalBudget: true);
            if (!StoragePartialVolume.IsCandidate(requested, nativeLimit, bookable))
                continue;

            var trade = EconomyUtils.GetTradeCost(goods, manager.GetBuffer<TradeCost>(site.Actor, true));
            float cost = 0.01f * (buying ? -bookable : bookable) *
                Math.Max(0.1f, buying ? -trade.m_BuyCost : trade.m_SellCost);
            int first = rows.Length;
            seeker.FindTargets(site.Actor, cost + site.QueueCost - 1000f * (bookable / (float)requested));
            if (rows.Length > first)
                (limits ??= new()).Add(site.Actor, bookable);
        }

        if (rows.Length == 0)
            return false;
        restored[owner] = (goods, target.m_Value, target.m_Value, limits);
        if (buffer.Length + rows.Length > buffer.Capacity)
            buffer.Capacity = buffer.Length + rows.Length;
        for (int i = 0; i < rows.Length; i++)
            buffer.AddNoResize(rows[i]);
        item.m_Buffer = buffer;
        return true;
    }

    private void Index()
    {
        // The native setup dependency is complete. Use its lookup data, road flags
        // and route parameters so each added target comes from a real lane anchor.
        seekerData = (PathfindTargetSeekerData)SeekerField.GetValue(setup);
        PruneFinishedOrders();
        var prefabRefs = seekerData.m_PrefabRef;
        var storageData = system.GetComponentLookup<StorageCompanyData>(true);
        var limits = system.GetComponentLookup<StorageLimitData>(true);
        sites.Clear();
        using var actors = localStorage.ToEntityArray(Allocator.Temp);
        foreach (var actor in actors)
        {
            bool cargo = manager.HasComponent<CargoTransportStation>(actor);
            if ((manager.HasComponent<Building>(actor) &&
                 BuildingUtils.CheckOption(manager.GetComponentData<Building>(actor), BuildingOption.Inactive)) ||
                (cargo && manager.HasComponent<TransportStation>(actor) &&
                 (manager.GetComponentData<TransportStation>(actor).m_Flags & TransportStationFlags.TransportStopsActive) == 0) ||
                (cargo && manager.HasBuffer<TripNeeded>(actor) && manager.GetBuffer<TripNeeded>(actor, true).Length >
                 ResourcePathfindSetup.kCargoStationMaxTripNeededQueue))
                continue;

            var prefab = manager.GetComponentData<PrefabRef>(actor).m_Prefab;
            if (!manager.HasComponent<StorageCompanyData>(prefab) || !manager.HasComponent<StorageLimitData>(prefab))
                continue;

            var storage = manager.GetComponentData<StorageCompanyData>(prefab);
            var capacity = manager.GetComponentData<StorageLimitData>(prefab);
            if (manager.HasBuffer<InstalledUpgrade>(actor))
            {
                var upgrades = manager.GetBuffer<InstalledUpgrade>(actor, true);
                UpgradeUtils.CombineStats(ref storage, upgrades, ref prefabRefs, ref storageData);
                UpgradeUtils.CombineStats(ref capacity, upgrades, ref prefabRefs, ref limits);
            }
            int perGoods = capacity.m_Limit / Math.Max(1, EconomyUtils.CountResources(storage.m_StoredResources));
            if (perGoods <= 0)
                continue;

            bool cargoStop = manager.HasComponent<TrainStop>(actor) || manager.HasComponent<ShipStop>(actor) ||
                manager.HasComponent<AirplaneStop>(actor);
            float queueCost = cargo ? QueueCost(actor, prefab) : 0f;
            sites.Add(new StorageSite(actor, cargo, cargoStop, storage.m_StoredResources, perGoods, queueCost));
        }
        indexed = true;
    }

    private void PruneFinishedOrders()
    {
        expiredOrders.Clear();
        foreach (var pair in restored)
            if (!manager.HasComponent<StorageTransfer>(pair.Key))
                expiredOrders.Add(pair.Key);
        foreach (var actor in expiredOrders)
            restored.Remove(actor);
    }

    private float QueueCost(Entity actor, Entity prefab)
    {
        float cost = manager.GetBuffer<StorageTransferRequest>(actor, true).Length *
            ResourcePathfindSetup.kCargoStationPerRequestPenalty;
        if (manager.HasComponent<TransportCompanyData>(prefab) && manager.HasBuffer<OwnedVehicle>(actor))
        {
            int maximum = manager.GetComponentData<TransportCompanyData>(prefab).m_MaxTransports;
            int used = manager.GetBuffer<OwnedVehicle>(actor, true).Length;
            if (maximum > 0 && used >= maximum)
                cost += used / (float)maximum * ResourcePathfindSetup.kCargoStationVehiclePenalty;
        }
        return cost;
    }

    private long NetStock(Entity actor, Resource goods)
    {
        var key = (actor, goods);
        if (netStock.TryGetValue(key, out long stock))
            return stock;
        stock = EconomyUtils.GetResources(goods, manager.GetBuffer<Resources>(actor, true));
        foreach (var transfer in manager.GetBuffer<StorageTransferRequest>(actor, true))
            if (transfer.m_Resource == goods)
                stock += (transfer.m_Flags & StorageTransferFlags.Incoming) != 0 ? transfer.m_Amount : -transfer.m_Amount;
        netStock.Add(key, stock);
        return stock;
    }
}
