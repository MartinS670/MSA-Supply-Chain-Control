using System;
using System.Collections.Generic;
using System.Linq;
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
using Unity.Mathematics;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using Connected = Game.Routes.Connected;
using ExtractorCompany = Game.Companies.ExtractorCompany;
using GarbageFacility = Game.Buildings.GarbageFacility;
using OutsideConnection = Game.Objects.OutsideConnection;
using PostFacility = Game.Buildings.PostFacility;
using ProcessingCompany = Game.Companies.ProcessingCompany;
using DeliveryTruck = Game.Vehicles.DeliveryTruck;
using StorageCompany = Game.Companies.StorageCompany;

namespace MSA.StockTools;

public sealed partial class StockToolUi
{
    private static readonly Resource[] Goods =
    {
        Resource.Textiles, Resource.Pharmaceuticals, Resource.ConvenienceFood, Resource.Beverages,
        Resource.Furniture, Resource.Electronics, Resource.Petrochemicals, Resource.Paper, Resource.Food,
        Resource.Plastics, Resource.Vehicles, Resource.Chemicals, Resource.Minerals, Resource.Grain, Resource.Timber,
        Resource.Metals, Resource.Wood, Resource.Stone, Resource.Oil, Resource.Meals, Resource.Vegetables,
        Resource.Ore, Resource.Fish, Resource.Cotton, Resource.Livestock, Resource.Coal, Resource.Concrete,
        Resource.Machinery, Resource.Steel
    };
    private static readonly Resource GoodsMask = Goods.Aggregate(Resource.NoResource, (mask, good) => mask | good);
    private EntityQuery buyers;
    private EntityQuery trips;
    private EntityQuery trucks;
    private EntityQuery loadingVehicles;

    private void CreateQueries()
    {
        ComponentType[] live = { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>() };
        buyers = GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<BuyingCompany>(), ComponentType.ReadOnly<CurrentTrading>() },
            None = live
        });
        trips = GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<TripNeeded>() },
            Any = new[]
            {
                ComponentType.ReadOnly<StorageCompany>(), ComponentType.ReadOnly<ProcessingCompany>(),
                ComponentType.ReadOnly<ExtractorCompany>(), ComponentType.ReadOnly<CommercialCompany>(),
                ComponentType.ReadOnly<IndustrialCompany>(), ComponentType.ReadOnly<OfficeCompany>()
            },
            None = live
        });
        trucks = GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<DeliveryTruck>(), ComponentType.ReadOnly<Target>() },
            None = live
        });
        loadingVehicles = GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<LoadingResources>() },
            None = live
        });
    }

    private bool Live(Entity entity) => entity != Entity.Null && EntityManager.Exists(entity) &&
        !EntityManager.HasComponent<Deleted>(entity) && !EntityManager.HasComponent<Destroyed>(entity) &&
        !EntityManager.HasComponent<Temp>(entity);

    private (Entity Property, Entity Actor, Entity Prefab, Resource Supports, int Capacity) Resolve(Entity selection, bool empty)
    {
        var manager = EntityManager;
        if (!Live(selection))
            throw new InvalidOperationException("Select an existing cargo terminal or warehouse.");

        var property = manager.HasComponent<PropertyRenter>(selection)
            ? manager.GetComponentData<PropertyRenter>(selection).m_Property : selection;
        if (!Live(property) || !manager.HasComponent<Building>(property) ||
            !manager.HasComponent<PrefabRef>(property) || manager.HasComponent<OutsideConnection>(property))
            throw new InvalidOperationException("Select a local cargo terminal or warehouse.");

        var buildingPrefab = manager.GetComponentData<PrefabRef>(property).m_Prefab;
        var actor = manager.HasComponent<StorageCompany>(property) ? property : Entity.Null;
        if (manager.HasBuffer<Renter>(property))
        {
            foreach (var renter in manager.GetBuffer<Renter>(property, true))
            {
                if (!Live(renter.m_Renter) ||
                    !(manager.HasComponent<StorageCompany>(renter.m_Renter) ||
                      (empty && HasIndustrialSignature(property, buildingPrefab, renter.m_Renter))))
                    continue;
                if (actor != Entity.Null && actor != renter.m_Renter)
                    throw new InvalidOperationException("The building has multiple possible stock actors.");
                actor = renter.m_Renter;
            }
        }
        if (!Live(actor) || !manager.HasBuffer<Resources>(actor) || !manager.HasComponent<PrefabRef>(actor) ||
            manager.HasComponent<OutsideConnection>(actor))
            throw new InvalidOperationException("The inventory owner cannot be verified.");

        var prefab = manager.GetComponentData<PrefabRef>(actor).m_Prefab;
        if (empty && HasIndustrialSignature(property, buildingPrefab, actor) && !manager.HasComponent<StorageCompany>(actor))
            return (property, actor, prefab, GoodsMask, 0);

        if (!manager.HasBuffer<StorageTransferRequest>(actor) || !manager.HasComponent<StorageCompanyData>(prefab) ||
            !manager.HasComponent<StorageLimitData>(prefab) || manager.HasComponent<ProcessingCompany>(actor))
            throw new InvalidOperationException("Cargo terminal or warehouse stock and its booking buffer are required.");

        bool cargo = actor == property && manager.HasComponent<CargoTransportStation>(actor) &&
            manager.HasComponent<CargoTransportStationData>(buildingPrefab);
        bool warehouse = actor != property && manager.HasComponent<PropertyRenter>(actor) &&
            manager.GetComponentData<PropertyRenter>(actor).m_Property == property &&
            (manager.HasComponent<IndustrialProperty>(property) ||
                (manager.HasComponent<IndustrialCompany>(actor) && !manager.HasComponent<CommercialCompany>(actor) &&
                 !manager.HasComponent<OfficeCompany>(actor)));
        bool otherService = ServiceExcluded(prefab) || ServiceExcluded(buildingPrefab);
        bool postal = manager.HasComponent<PostFacility>(property) || manager.HasComponent<PostFacilityData>(buildingPrefab);
        bool waste = manager.HasComponent<GarbageFacility>(property) || manager.HasComponent<GarbageFacilityData>(buildingPrefab);
        if ((!cargo && !warehouse) || postal || waste || otherService)
            throw new InvalidOperationException("This tool applies to local cargo terminals and warehouses.");

        var storage = manager.GetComponentData<StorageCompanyData>(prefab);
        var limit = manager.GetComponentData<StorageLimitData>(prefab);
        if (manager.HasBuffer<InstalledUpgrade>(actor))
        {
            var prefabs = GetComponentLookup<PrefabRef>(true);
            var stores = GetComponentLookup<StorageCompanyData>(true);
            var limits = GetComponentLookup<StorageLimitData>(true);
            var upgrades = manager.GetBuffer<InstalledUpgrade>(actor, true);
            UpgradeUtils.CombineStats(ref storage, upgrades, ref prefabs, ref stores);
            UpgradeUtils.CombineStats(ref limit, upgrades, ref prefabs, ref limits);
        }
        if ((storage.m_StoredResources & GoodsMask) == 0 || limit.m_Limit <= 0)
            throw new InvalidOperationException("The compatible stock and capacity cannot be verified.");

        int capacity = limit.m_Limit;
        if (warehouse)
        {
            bool hasLevel = manager.HasComponent<SpawnableBuildingData>(buildingPrefab);
            var spawnable = hasLevel ? manager.GetComponentData<SpawnableBuildingData>(buildingPrefab)
                : new SpawnableBuildingData { m_Level = 1 };
            var building = hasLevel && manager.HasComponent<BuildingData>(buildingPrefab)
                ? manager.GetComponentData<BuildingData>(buildingPrefab) : new BuildingData { m_LotSize = new int2(1, 1) };
            capacity = limit.GetAdjustedLimitForWarehouse(spawnable, building);
        }
        return (property, actor, prefab, storage.m_StoredResources, capacity);
    }

    private bool HasIndustrialSignature(Entity property, Entity prefab, Entity actor)
    {
        var manager = EntityManager;
        return (manager.HasComponent<Signature>(property) || manager.HasComponent<SignatureBuildingData>(prefab)) &&
            manager.HasComponent<ProcessingCompany>(actor) && !manager.HasComponent<ExtractorCompany>(actor) &&
            !manager.HasComponent<CommercialCompany>(actor) && !manager.HasComponent<OfficeCompany>(actor) &&
            manager.HasComponent<PropertyRenter>(actor) && manager.GetComponentData<PropertyRenter>(actor).m_Property == property;
    }

    private bool ServiceExcluded(Entity prefab)
    {
        var manager = EntityManager;
        if (!manager.HasComponent<ServiceObjectData>(prefab))
            return false;
        var service = manager.GetComponentData<ServiceObjectData>(prefab).m_Service;
        return !manager.HasComponent<ServiceData>(service) ||
            manager.GetComponentData<ServiceData>(service).m_Service != Game.City.CityService.Transportation;
    }

    private Dictionary<Resource, int> ReadInventory(Entity actor)
    {
        var result = new Dictionary<Resource, int>();
        foreach (var row in EntityManager.GetBuffer<Resources>(actor, true))
        {
            if (row.m_Resource != Resource.Money && row.m_Amount < 0 || !result.TryAdd(row.m_Resource, row.m_Amount))
                throw new InvalidOperationException("A stock buffer has negative or duplicate rows.");
        }
        return result;
    }

    private StorageTransferRequest[] ReadBookings(Entity actor)
    {
        if (!EntityManager.HasBuffer<StorageTransferRequest>(actor))
            return Array.Empty<StorageTransferRequest>();
        var rows = EntityManager.GetBuffer<StorageTransferRequest>(actor, true);
        if (rows.Length > 4096)
            throw new InvalidOperationException("The stock has too many booking rows to review safely.");
        var result = new StorageTransferRequest[rows.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            if (rows[i].m_Amount < 0)
                throw new InvalidOperationException("A booking has a negative quantity.");
            result[i] = rows[i];
        }
        return result;
    }

    private (Dictionary<Resource, long> Outgoing, long Incoming) ReadCommitments(Entity source, Entity destination,
        Entity sourceProperty, Entity destinationProperty, StorageTransferRequest[] sourceRows,
        StorageTransferRequest[] destinationRows, IReadOnlyList<Resource> goods)
    {
        var manager = EntityManager;
        var outstanding = new Dictionary<(Entity Buyer, Resource Good), long>();
        var guest = new Dictionary<(Entity Buyer, Resource Good), long>();
        var guestVehicles = new HashSet<Entity>();
        var outgoing = new Dictionary<Resource, long>();
        long incoming = 0;
        foreach (var row in sourceRows)
            if ((row.m_Flags & StorageTransferFlags.Incoming) == 0)
                Add(outgoing, row.m_Resource, row.m_Amount);
        foreach (var row in destinationRows)
            if ((row.m_Flags & StorageTransferFlags.Incoming) != 0)
                incoming = checked(incoming + row.m_Amount);

        using var buyerEntities = buyers.ToEntityArray(Allocator.Temp);
        foreach (var buyer in buyerEntities)
        {
            var partner = manager.GetComponentData<BuyingCompany>(buyer).m_LastTradePartner;
            bool fromSource = partner == source || partner == sourceProperty;
            bool toDestination = buyer == destination;
            if (!fromSource && !toDestination)
                continue;
            foreach (var row in manager.GetBuffer<CurrentTrading>(buyer, true))
            {
                if (row.m_TradingResourceAmount <= 0)
                    continue;
                if (fromSource)
                    Add(outstanding, (buyer, row.m_TradingResource), row.m_TradingResourceAmount);
                if (toDestination && IsInventoryResource(row.m_TradingResource))
                    incoming = checked(incoming + row.m_TradingResourceAmount);
            }
        }

        using var tripOwners = trips.ToEntityArray(Allocator.Temp);
        foreach (var owner in tripOwners)
        {
            foreach (var trip in manager.GetBuffer<TripNeeded>(owner, true))
            {
                if (trip.m_Data <= 0)
                    continue;
                if (trip.m_Purpose == Game.Citizens.Purpose.CompanyShopping &&
                    (trip.m_TargetAgent == source || trip.m_TargetAgent == sourceProperty))
                    Add(outstanding, (owner, trip.m_Resource), trip.m_Data);
                if (destination != Entity.Null && trip.m_Purpose == Game.Citizens.Purpose.Exporting &&
                    (trip.m_TargetAgent == destination || trip.m_TargetAgent == destinationProperty))
                    incoming = checked(incoming + trip.m_Data);
                if (owner == source && trip.m_Purpose == Game.Citizens.Purpose.Exporting)
                    Add(outgoing, trip.m_Resource, trip.m_Data);
            }
        }

        var truckLookup = GetComponentLookup<DeliveryTruck>(true);
        var layouts = GetBufferLookup<LayoutElement>(true);
        if (manager.HasBuffer<GuestVehicle>(source))
        {
            foreach (var row in manager.GetBuffer<GuestVehicle>(source, true))
            {
                if (!Live(row.m_Vehicle) || !guestVehicles.Add(row.m_Vehicle))
                    continue;
                var owner = manager.HasComponent<Owner>(row.m_Vehicle)
                    ? manager.GetComponentData<Owner>(row.m_Vehicle).m_Owner : Entity.Null;
                foreach (var good in goods)
                {
                    int amount = VehicleUtils.GetBuyingTrucksLoad(row.m_Vehicle, good, ref truckLookup, ref layouts);
                    if (amount > 0)
                        Add(guest, (owner, good), amount);
                }
            }
        }
        foreach (var amount in guest)
        {
            Add(outgoing, amount.Key.Good, amount.Value);
            if (outstanding.TryGetValue(amount.Key, out long promised))
                outstanding[amount.Key] = Math.Max(0, promised - amount.Value);
        }
        foreach (var amount in outstanding)
            Add(outgoing, amount.Key.Good, amount.Value);

        using var truckEntities = trucks.ToEntityArray(Allocator.Temp);
        foreach (var vehicle in truckEntities)
        {
            var truck = manager.GetComponentData<DeliveryTruck>(vehicle);
            if (truck.m_Amount <= 0 || (truck.m_State & DeliveryTruckFlags.TransactionCancelled) != 0 ||
                (truck.m_State & DeliveryTruckFlags.StorageTransfer) != 0)
                continue;
            var target = manager.GetComponentData<Target>(vehicle).m_Target;
            if (destination != Entity.Null && (truck.m_State & DeliveryTruckFlags.Loaded) != 0 &&
                (target == destination || target == destinationProperty))
                incoming = checked(incoming + truck.m_Amount);
            if ((truck.m_State & DeliveryTruckFlags.Buying) != 0 && (target == source || target == sourceProperty) &&
                !guestVehicles.Contains(vehicle))
                Add(outgoing, truck.m_Resource, truck.m_Amount);
        }
        return (outgoing, incoming);
    }

    private static void Add<TKey>(Dictionary<TKey, long> amounts, TKey key, long amount) where TKey : notnull
    {
        amounts.TryGetValue(key, out long previous);
        amounts[key] = checked(previous + amount);
    }

    private Entity LoadingStation(Entity vehicle)
    {
        var manager = EntityManager;
        return manager.HasComponent<Target>(vehicle)
            ? BookingStorageAtTarget(manager.GetComponentData<Target>(vehicle).m_Target) : Entity.Null;
    }

    private Entity BookingStorageAtTarget(Entity target)
    {
        var manager = EntityManager;
        if (Live(target) && manager.HasComponent<Connected>(target))
            target = manager.GetComponentData<Connected>(target).m_Connected;
        for (int depth = 0; depth < 32 && Live(target); depth++)
        {
            if (manager.HasComponent<StorageCompany>(target))
                return target;
            if (!manager.HasComponent<Owner>(target))
                break;
            target = manager.GetComponentData<Owner>(target).m_Owner;
        }
        return Entity.Null;
    }

    private static bool IsPhysicalGood(Resource resource) => Goods.Contains(resource) || resource == Resource.Garbage;

    internal static bool IsDirectResource(Resource resource) =>
        resource is not (Resource.UnsortedMail or Resource.LocalMail or Resource.OutgoingMail) &&
        IsInventoryResource(resource);

    private static bool IsInventoryResource(Resource resource)
    {
        ulong value = unchecked((ulong)resource);
        return resource != Resource.Money && value != 0 && (value & (value - 1)) == 0 &&
            Enum.IsDefined(typeof(Resource), resource);
    }
}
