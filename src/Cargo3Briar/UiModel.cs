using System;
using System.Collections.Generic;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using StorageCompany = Game.Companies.StorageCompany;
using ExtractorCompany = Game.Companies.ExtractorCompany;
using ProcessingCompany = Game.Companies.ProcessingCompany;

namespace Cargo3.Briar;

internal sealed class UiPartner
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public int Priority { get; set; } = 1;
}

internal class UiPolicyEdit
{
    public int BuyMode { get; set; }
    public int SellMode { get; set; }
    public int? BuySource { get; set; }
    public int? SellConsumerMode { get; set; }
    public UiPartner[] BuyPartners { get; set; } = Array.Empty<UiPartner>();
    public UiPartner[] SellPartners { get; set; } = Array.Empty<UiPartner>();
    public UiPartner[] BuyDistricts { get; set; } = Array.Empty<UiPartner>();
    public UiPartner[] SellDistricts { get; set; } = Array.Empty<UiPartner>();
    public UiPartner[] BuyDeniedPartners { get; set; }
    public UiPartner[] SellDeniedPartners { get; set; }
    public UiPartner[] BuyDeniedDistricts { get; set; }
    public UiPartner[] SellDeniedDistricts { get; set; }
    public int MinKg { get; set; }
    public int TargetKg { get; set; }
    public int MaxKg { get; set; }
    public int SellStartKg { get; set; }
    public int ReserveKg { get; set; }
    public int MinOrderKg { get; set; }
    public int MaxOrderKg { get; set; }
    public int? PreferredWaitMinutes { get; set; }
    public bool IndependentFlow { get; set; }
    public StockOrderOverride StockOverride { get; set; }
}

internal sealed class UiPolicyView : UiPolicyEdit
{
    public string Source { get; set; } = "";
    public bool StockConfigured { get; set; }
    public string StockMode { get; set; }
    public UiStockLevels StockLevels { get; set; }
}

internal sealed class UiStockLevels
{
    public string Mode { get; set; }
    public int MinPercent { get; set; }
    public int TargetPercent { get; set; }
    public int MinKg { get; set; }
    public int TargetKg { get; set; }
    public int MaxKg { get; set; }
    public int MinOrderKg { get; set; }
    public bool Local { get; set; }
}

internal sealed class UiGoodsOverview
{
    public string Goods { get; set; }
    public UiStockLevels StockLevels { get; set; }
    public UiStockRule StockRule { get; set; }
    public UiPolicyView TradeRule { get; set; }
    public int BuyMode { get; set; }
    public int SellMode { get; set; }
    public int MinKg { get; set; }
    public int TargetKg { get; set; }
    public int MaxKg { get; set; }
    public string[] BuyPartners { get; set; }
    public string[] BuyDistricts { get; set; }
    public string[] SellPartners { get; set; }
    public string[] SellDistricts { get; set; }
}

internal sealed class UiStockRule
{
    public int MinKg { get; set; }
    public int TargetKg { get; set; }
    public int MaxKg { get; set; }
    public int SellStartKg { get; set; }
    public int ReserveKg { get; set; }
    public int MinOrderKg { get; set; }
    public int MaxOrderKg { get; set; }
}

internal static class UiActors
{
    internal static readonly string[] TradingRoles = { "Commercial", "Office", "Industry", "Signature", "Extractor", "Cargo", "Warehouse" };
    private const Resource Mail = Resource.UnsortedMail | Resource.LocalMail | Resource.OutgoingMail;
    private const Resource TerminalServices = Mail | Resource.Garbage;
    private static readonly Resource[] NamedGoods = Array.FindAll((Resource[])Enum.GetValues(typeof(Resource)),
        resource => resource > Resource.Money && resource < Resource.Last);

    internal static bool Exists(EntityManager em, Entity entity) =>
        entity != Entity.Null && em.Exists(entity) && !em.HasComponent<Deleted>(entity) &&
        !em.HasComponent<Destroyed>(entity) && !em.HasComponent<Temp>(entity);

    internal static Entity Property(EntityManager em, Entity entity)
    {
        if (!Exists(em, entity)) return Entity.Null;
        if (em.HasComponent<PropertyRenter>(entity))
        {
            var property = em.GetComponentData<PropertyRenter>(entity).m_Property;
            if (Exists(em, property)) return property;
        }
        return entity;
    }

    internal static Entity Company(EntityManager em, Entity building)
    {
        if (em.HasComponent<CompanyData>(building)) return building;
        if (!em.HasBuffer<Renter>(building)) return Entity.Null;
        var renters = em.GetBuffer<Renter>(building, true);
        for (int i = 0; i < renters.Length; ++i)
        {
            var renter = renters[i].m_Renter;
            if (Exists(em, renter) && em.HasComponent<CompanyData>(renter)) return renter;
        }
        return Entity.Null;
    }

    internal static string Role(EntityManager em, Entity entity)
    {
        var building = Property(em, entity);
        if (building == Entity.Null) return "";
        if (em.HasComponent<District>(building)) return "District";
        var prefab = Prefab(em, building);
        if (em.HasComponent<CargoTransportStation>(building) ||
            (prefab != Entity.Null && em.HasComponent<CargoTransportStationData>(prefab))) return "Cargo";

        var actor = em.HasComponent<CompanyData>(entity) ? entity : Company(em, building);
        if (actor != Entity.Null && em.HasComponent<StorageCompany>(actor)) return "Warehouse";
        if (prefab != Entity.Null && em.HasComponent<StorageCompanyData>(prefab)) return "Warehouse";
        if (actor != Entity.Null && em.HasComponent<ExtractorCompany>(actor)) return "Extractor";
        if (prefab != Entity.Null && em.HasComponent<SignatureBuildingData>(prefab) && actor != Entity.Null)
            return "Signature";
        if (prefab != Entity.Null && em.HasComponent<SpawnableBuildingData>(prefab))
        {
            var zonePrefab = em.GetComponentData<SpawnableBuildingData>(prefab).m_ZonePrefab;
            if (Exists(em, zonePrefab) && em.HasComponent<ZoneData>(zonePrefab))
            {
                var zone = em.GetComponentData<ZoneData>(zonePrefab);
                if (zone.IsOffice()) return "Office";
                if (zone.m_AreaType == Game.Zones.AreaType.Commercial) return "Commercial";
                if (zone.m_AreaType == Game.Zones.AreaType.Industrial) return "Industry";
            }
        }
        if (actor != Entity.Null && em.HasComponent<ServiceAvailable>(actor)) return "Commercial";
        if (actor != Entity.Null && em.HasComponent<ProcessingCompany>(actor)) return "Industry";
        return "";
    }

    internal static string[] Goods(EntityManager em, Entity building, string role)
    {
        if (role == "District") return Names(Resource.All);
        var company = Company(em, building);
        var prefab = Prefab(em, company != Entity.Null ? company : building);
        bool storage = role is "Cargo" or "Warehouse";
        if (role == "Cargo" && (prefab == Entity.Null || !em.HasComponent<StorageCompanyData>(prefab)))
            return Names(Resource.All, storage);
        if (prefab == Entity.Null) return Array.Empty<string>();

        if (em.HasComponent<StorageCompanyData>(prefab))
        {
            var stored = em.GetComponentData<StorageCompanyData>(prefab).m_StoredResources;
            return Names(stored, storage);
        }
        if (!em.HasComponent<IndustrialProcessData>(prefab)) return Array.Empty<string>();

        var process = em.GetComponentData<IndustrialProcessData>(prefab);
        var goods = process.m_Output.m_Resource;
        if (role != "Extractor") goods |= process.m_Input1.m_Resource | process.m_Input2.m_Resource;
        return Names(goods);
    }

    internal static bool IsMail(Resource resource) => (resource & Mail) != 0;

    internal static bool CargoHasMultipleTradeGoods(EntityManager em, Entity building)
    {
        var company = Company(em, building);
        var prefab = Prefab(em, company == Entity.Null ? building : company);
        if (prefab == Entity.Null || !em.HasComponent<StorageCompanyData>(prefab))
            return true;
        var resources = em.GetComponentData<StorageCompanyData>(prefab).m_StoredResources;
        ulong goods = (ulong)(resources & ~(TerminalServices | Resource.Money | Resource.Last));
        return goods != 0 && (goods & (goods - 1)) != 0;
    }

    internal static bool MatchesRecipe(EntityManager em, Entity building, Resource goods, bool produces)
    {
        var company = Company(em, building);
        var prefab = Prefab(em, company != Entity.Null ? company : building);
        if (prefab == Entity.Null || !em.HasComponent<IndustrialProcessData>(prefab))
            return false;
        var process = em.GetComponentData<IndustrialProcessData>(prefab);
        return (goods & (produces ? process.m_Output.m_Resource :
            process.m_Input1.m_Resource | process.m_Input2.m_Resource)) != 0;
    }

    private static string[] Names(Resource goods, bool storage = false)
    {
        if (storage) goods &= ~TerminalServices;
        var result = new List<string>();
        foreach (var resource in NamedGoods)
            if ((goods & resource) != 0) result.Add(resource.ToString());
        return result.ToArray();
    }

    private static Entity Prefab(EntityManager em, Entity entity)
    {
        if (!em.HasComponent<PrefabRef>(entity)) return Entity.Null;
        var prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
        return Exists(em, prefab) ? prefab : Entity.Null;
    }
}
