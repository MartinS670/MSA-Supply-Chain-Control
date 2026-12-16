using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Prefabs;
using Game.UI;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using ExtractorCompany = Game.Companies.ExtractorCompany;
using OutsideConnection = Game.Objects.OutsideConnection;
using ProcessingCompany = Game.Companies.ProcessingCompany;
using StorageCompany = Game.Companies.StorageCompany;

namespace Cargo3.Briar;

internal static partial class BriarRuntime
{
    private static readonly Dictionary<string, Entity> Actors = new(StringComparer.Ordinal);
    private static readonly Dictionary<Entity, string> ActorKeys = new();
    private static readonly Dictionary<Entity, string> Roles = new();
    private static readonly Dictionary<string, Entity> Districts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(Entity Owner, Resource Goods), PolicyRule> EvaluatedRules = new();
    private static readonly Dictionary<Entity, string> PolicyRoles = new();
    private static readonly Dictionary<(Entity Owner, Resource Goods, bool Buy), TradeRule> TradeRules = new();
    private static readonly Dictionary<Entity, List<StockRule>> StockRules = new();
    private static PolicyDocument profile;
    private static PolicyOverrides local = new();
    private static Resource affectedGoods;
    private static bool commonGoods;
    private static PrefabSystem prefabs;
    private static NameSystem names;
    private static EntityManager em;

    internal static string Status { get; set; } = "Load a city.";
    internal static bool HasLoadedProfile => profile != null;
    internal static bool IsReady => HasLoadedProfile && NativeTradeGate.Verified &&
        !SteeringPaused &&
        (DiagnosticStages.FullTestActive || (UiRegistration.Options?.Enabled ?? true));
    internal static bool SteeringPaused { get; private set; }
    internal static bool HasTradeWork => commonGoods || affectedGoods != Resource.NoResource ||
        UsesNewStockPlanning || BaseStockOrders is { Valid: true } && DiagnosticStages.StockRefillEnabled;
    internal static Entity Terminal { get; private set; }
    internal static bool WholeMap => string.Equals(profile?.Scope, "WholeMap", StringComparison.Ordinal);
    internal static int ResolvedRuleCount => EvaluatedRules.Count;
    internal static int PolicyRevision { get; private set; }
    internal static bool IsExportReplay => false;
    internal readonly struct StockRule
    {
        internal readonly Resource Goods;
        internal readonly int Minimum;
        internal readonly int Target;
        internal readonly int Maximum;
        internal readonly int MinBatch;
        internal readonly int MaxBatch;

        internal StockRule(Resource goods, int minimum, int target, int maximum, int minBatch, int maxBatch)
        {
            Goods = goods;
            Minimum = minimum;
            Target = target;
            Maximum = maximum;
            MinBatch = minBatch;
            MaxBatch = maxBatch;
        }
    }
    private static string Folder => Path.Combine(UnityEngine.Application.persistentDataPath, "ModsData", "Cargo3Briar");

    internal static void Reset()
    {
        profile = null;
        RestoreStorageRefilling(null);
        SteeringPaused = false;
        local = new();
        Terminal = Entity.Null;
        em = default;
        prefabs = null;
        names = null;
        Actors.Clear();
        ActorKeys.Clear();
        Roles.Clear();
        Districts.Clear();
        EvaluatedRules.Clear();
        PolicyRoles.Clear();
        TradeRules.Clear();
        DistrictTradeRules.Clear();
        StoragePolicyDistricts.Clear();
        StockRules.Clear();
        PolicyRevision++;
        affectedGoods = Resource.NoResource;
        commonGoods = false;
        Status = "Load a city.";
    }

    internal static bool TrySetSteeringPaused(bool value)
    {
        if (!HasLoadedProfile)
            return false;
        if (SteeringPaused != value)
        {
            SteeringPaused = value;
            PolicyRevision++;
        }
        return true;
    }

    internal static void Load(EntityManager manager, PrefabSystem prefabSystem, NameSystem nameSystem,
        NativeArray<Entity> buildings, string cityName, string savedPolicy)
    {
        Reset();
        em = manager;
        prefabs = prefabSystem;
        names = nameSystem;
        LoadDistricts();

        var (document, overrides, origin, sourceText, paused) = ReadOrdinaryPolicy(cityName, savedPolicy);
        SteeringPaused = paused;

        var identities = document.Actors.Concat(overrides.Actors).GroupBy(actor => actor.Key, StringComparer.Ordinal)
            .Select(group => group.First()).ToArray();
        var upgraded = new List<string>();
        foreach (var pair in MatchBuildings(identities, buildings, upgraded))
        {
            Actors.Add(pair.Key, pair.Value);
            ActorKeys.TryAdd(pair.Value, pair.Key);
        }
        if (upgraded.Count > 0)
            DiagnosticStages.Mark("PROFILE_PREFAB_UPGRADE_MATCH", $"count={upgraded.Count} keys={string.Join(",", upgraded)}");
        if (!string.IsNullOrEmpty(document.Station) && Actors.TryGetValue(document.Station, out var identified) &&
            em.HasComponent<CargoTransportStation>(identified))
            Terminal = identified;

        profile = document;
        local = overrides;
        Rebuild();
        var digest = PolicyHash(sourceText);
        var overridesDigest = PolicyHash(JsonConvert.SerializeObject(local, PolicyJson));
        DiagnosticStages.Mark("PROFILE_SOURCE", $"file={origin} sha256={digest} " +
            $"overrides_sha256={overridesDigest} scope={document.Scope} source={document.PolicySource} " +
            $"city={cityName} local_overrides={local.Rules.Count}");
        int missing = identities.Count(actor => !Actors.ContainsKey(actor.Key));
        int stockLocations = StorageOrderPolicies().Select(rule => rule.Property).Distinct().Count();
        Status = $"{cityName ?? "City policy"} · Rules: {EvaluatedRules.Count} · " +
            $"Stock order locations: {stockLocations} · Unmatched buildings: {missing}";
        if (profile.Conflicts.Length > 0)
            Status += $" · Profile conflicts: {profile.Conflicts.Length}";
        Mod.Log.Info(Status);
        foreach (var row in identities.Where(actor => !Actors.ContainsKey(actor.Key)))
            Mod.Log.Warn($"Unmatched policy object: {row.Key}, {row.Name}, {row.Prefab}, {row.X}, {row.Z}");
        foreach (var conflict in profile.Conflicts)
            Mod.Log.Warn($"{conflict.Code}: {conflict.Goods} · {ConflictMessage(conflict)}");
    }

    private static (PolicyDocument Profile, PolicyOverrides Overrides, string Origin, string Raw,
        bool SteeringPaused) ReadOrdinaryPolicy(string cityName, string savedPolicy)
    {
        if (!string.IsNullOrEmpty(savedPolicy))
        {
            var state = JsonConvert.DeserializeObject<PolicySaveState>(savedPolicy, PolicyJson);
            if (state?.Format != 1)
                throw new InvalidDataException("The saved Cargo 3 policy format is unsupported.");
            ValidateDocument(state.Profile);
            ValidateOverrides(state.Overrides);
            RestoreStorageRefilling(state.StorageRefilling);
            return (state.Profile, state.Overrides, "game save", savedPolicy, state.SteeringPaused);
        }
        return (new PolicyDocument { Format = 1, Scope = "WholeMap", PolicySource = cityName },
            new PolicyOverrides(), "new city policy", "", false);
    }

    private static string PolicyHash(string text)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
    }

    private static void LoadDistricts()
    {
        Districts.Clear();
        foreach (var pair in FindDistricts())
            Districts.Add(pair.Key, pair.Value);
    }

    private static Dictionary<string, Entity> FindDistricts()
    {
        var result = new Dictionary<string, Entity>(StringComparer.OrdinalIgnoreCase);
        using var districtQuery = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Areas.District>());
        using var districtEntities = districtQuery.ToEntityArray(Allocator.Temp);
        foreach (var district in districtEntities)
        {
            if (!UiActors.Exists(em, district)) continue;
            RegisterDistrict(result, Name(district), district);
            if (em.HasBuffer<RandomLocalizationIndex>(district))
            {
                var index = em.GetBuffer<RandomLocalizationIndex>(district, true);
                if (index.Length > 0)
                    RegisterDistrict(result, "@DistrictIndex:" + index[0].m_Index.ToString(CultureInfo.InvariantCulture), district);
            }
        }
        return result;
    }

    private static string ConflictMessage(PolicyConflict conflict) => conflict.Code switch
    {
        "BriarBuyClosed" => "A cargo terminal blocks purchases of this resource, but selected suppliers still list it as a buyer.",
        "UnresolvedDistrict" => "The profile contains trade rules for a district that could not be identified.",
        _ => conflict.Message
    };

    private static void RegisterDistrict(Dictionary<string, Entity> districts, string name, Entity district)
    {
        if (name.Length != 0 && !districts.TryAdd(name, district) && districts[name] != district)
            districts[name] = Entity.Null;
    }

    private static string PrefabName(Entity actor) =>
        em.HasComponent<PrefabRef>(actor) &&
        prefabs.TryGetPrefab<PrefabBase>(em.GetComponentData<PrefabRef>(actor), out var prefab) ? prefab.name : "";

    private static void Rebuild()
    {
        EvaluatedRules.Clear();
        PolicyRoles.Clear();
        TradeRules.Clear();
        StockRules.Clear();
        PolicyRevision++;
        Roles.Clear();
        affectedGoods = Resource.NoResource;
        commonGoods = false;
        foreach (var row in profile.Rules)
            Put(row);
        foreach (var row in profile.Removed)
            if (Actors.TryGetValue(row.Owner, out var owner) && TryGoods(row.Goods, out var goods))
                EvaluatedRules.Remove((owner, goods));
        foreach (var row in local.Removed)
            if (Actors.TryGetValue(row.Owner, out var owner) && TryGoods(row.Goods, out var goods))
                EvaluatedRules.Remove((owner, goods));
        foreach (var row in local.Rules)
            Put(row);
        foreach (var item in EvaluatedRules)
        {
            var (owner, goods) = item.Key;
            var rule = item.Value;
            if (!Roles.TryGetValue(owner, out var role))
                Roles.Add(owner, role = UiRegistration.UiRoleFor(em, owner));
            // Keep saved rows available for export, but do not compile Software into steering rules.
            if (!ManagesTradeResource(goods))
                continue;
            bool hasBuyFilter = rule.HasBuyFilter;
            bool hasSellFilter = rule.HasSellFilter;
            if (rule.BuyConfigured)
                TradeRules.Add((owner, goods, true), hasBuyFilter ? new TradeRule(rule, true) : null);
            if (rule.SellConfigured)
                TradeRules.Add((owner, goods, false), hasSellFilter ? new TradeRule(rule, false) : null);
            if (goods != Resource.NoResource && rule.BuyMode != 4 && rule.StockConfigured &&
                rule.Minimum > 0 && rule.Target >= rule.Minimum &&
                (WholeMap ? (rule.NativeRefillEligible ?? owner == Terminal) && role == "Cargo" : owner == Terminal))
            {
                if (!StockRules.TryGetValue(owner, out var list))
                    StockRules.Add(owner, list = new List<StockRule>());
                list.Add(new StockRule(goods, rule.Minimum, rule.Target, rule.Maximum, rule.MinBatch, rule.MaxBatch));
            }
            if (hasBuyFilter || hasSellFilter)
                PolicyRoles.TryAdd(owner, role);
            if (!hasBuyFilter && !hasSellFilter && !rule.StockConfigured && rule.NativeStock is not { Valid: true })
                continue;
            if (goods == Resource.NoResource)
                commonGoods = true;
            else
                affectedGoods |= goods;
        }
        CompileDistrictRules();
    }

    private static void Put(PolicyRule row)
    {
        if (Actors.TryGetValue(row.Owner, out var owner) && TryGoods(row.Goods, out var goods))
            EvaluatedRules[(owner, goods)] = row;
    }

    internal static bool TryGoods(string goods, out Resource value)
    {
        if (goods == "*")
        {
            value = Resource.NoResource;
            return true;
        }
        if (!Enum.TryParse(goods, false, out value))
            return false;
        var bits = (ulong)value;
        return bits != 0 && (bits & (bits - 1)) == 0 && value != Resource.Money;
    }

    internal static Entity Property(Entity actor)
    {
        if (actor == Entity.Null || ActorKeys.ContainsKey(actor) || !em.Exists(actor) || !em.HasComponent<PropertyRenter>(actor))
            return actor;
        Entity property = em.GetComponentData<PropertyRenter>(actor).m_Property;
        return property == Entity.Null ? actor : property;
    }

    internal static Entity District(Entity property) =>
        property != Entity.Null && em.Exists(property) && em.HasComponent<CurrentDistrict>(property)
            ? em.GetComponentData<CurrentDistrict>(property).m_District : Entity.Null;

    private static string Name(Entity actor) => actor != Entity.Null && em.Exists(actor)
        ? names.GetRenderedLabelName(actor)?.Trim() ?? "" : "";

    private static PolicyRule Effective(Entity owner, Resource goods, bool buy) =>
        AppliedDistrictPolicy(owner, goods, buy) ?? EffectiveBuilding(owner, goods, buy);

    private static PolicyRule EffectiveBuilding(Entity owner, Resource goods, bool buy)
    {
        if (EvaluatedRules.TryGetValue((owner, goods), out var specific) && (buy ? specific.BuyConfigured : specific.SellConfigured))
            return specific;
        if (EvaluatedRules.TryGetValue((owner, Resource.NoResource), out var fallback) && (buy ? fallback.BuyConfigured : fallback.SellConfigured))
            return fallback;
        return null;
    }

    internal static bool ManagesTradeResource(Resource goods) => goods != Resource.Software;

    internal static bool HasRelevantResource(Resource goods) => ManagesTradeResource(goods) &&
        (UsesNewStockPlanning || commonGoods || (affectedGoods & goods) != 0 ||
         BaseStockOrders is { Valid: true } && DiagnosticStages.StockRefillEnabled && Array.IndexOf(StorageGoods, goods) >= 0);
    internal static bool HasClosedStoragePurchase(Entity property, Resource goods) =>
        CandidateRule(property, goods, buy: true)?.RejectsAll == true && StockRole(property) is "Cargo" or "Warehouse";

    internal static TradeRule CandidateRule(Entity property, Resource goods, bool buy)
    {
        if (!ManagesTradeResource(goods))
            return null;
        var district = DistrictPolicyFor(property, goods, buy, out var role);
        if (district?.Policy != null)
            return (UiRegistration.Options?.AppliesTo(role) ?? true) ? district.Trade : null;
        return BuildingCandidateRule(property, goods, buy);
    }

    private static TradeRule BuildingCandidateRule(Entity property, Resource goods, bool buy) =>
        PolicyRoles.TryGetValue(property, out var role) && (UiRegistration.Options?.AppliesTo(role) ?? true) &&
        (TradeRules.TryGetValue((property, goods, buy), out var rule) ||
            TradeRules.TryGetValue((property, Resource.NoResource, buy), out rule)) ? rule : null;

    internal sealed class TradeRule
    {
        private readonly int mode;
        private readonly int buySource;
        private readonly int sellConsumerMode;
        private readonly bool hasChoices;
        private readonly Dictionary<Entity, int> partners;
        private readonly Dictionary<Entity, int> districts;
        private readonly HashSet<Entity> deniedPartners;
        private readonly HashSet<Entity> deniedDistricts;

        internal int WaitMinutes => mode == 5 && hasChoices
            ? Math.Clamp(UiRegistration.Options?.PartnerWaitMinutes ?? UiOptions.CentralPartnerWaitDefault, 1, 1440)
            : 0;
        internal bool RejectsAll => mode == 4;
        internal int PolicyMode => mode;
        internal bool HasControl => mode != 0 || buySource != 0 || sellConsumerMode == 2 ||
            deniedPartners != null || deniedDistricts != null;

        internal static bool Equivalent(TradeRule left, TradeRule right) => ReferenceEquals(left, right) ||
            left != null && right != null && left.mode == right.mode && left.buySource == right.buySource &&
            left.sellConsumerMode == right.sellConsumerMode && left.hasChoices == right.hasChoices &&
            SameTiers(left.partners, right.partners) && SameTiers(left.districts, right.districts) &&
            SameDenials(left.deniedPartners, right.deniedPartners) &&
            SameDenials(left.deniedDistricts, right.deniedDistricts);

        private static bool SameTiers(Dictionary<Entity, int> left, Dictionary<Entity, int> right)
        {
            if (ReferenceEquals(left, right))
                return true;
            if (left == null || right == null || left.Count != right.Count)
                return false;
            foreach (var pair in left)
                if (!right.TryGetValue(pair.Key, out int rank) || rank != pair.Value)
                    return false;
            return true;
        }

        private static bool SameDenials(HashSet<Entity> left, HashSet<Entity> right) =>
            ReferenceEquals(left, right) || left != null && right != null && left.SetEquals(right);

        internal TradeRule(PolicyRule rule, bool buy)
        {
            var properties = buy ? rule.BuyPartnerTiers : rule.SellPartnerTiers;
            var districtTiers = buy ? rule.BuyDistrictTiers : rule.SellDistrictTiers;
            hasChoices = HasChoices(properties) || HasChoices(districtTiers);
            mode = TradePreference.Mode(buy ? rule.BuyMode : rule.SellMode, hasChoices);
            buySource = buy ? rule.BuySource : 0;
            sellConsumerMode = buy ? 0 : rule.SellConsumerMode;
            partners = mode is 3 or 4 ? null : CompileTiers(properties, Actors);
            districts = mode is 2 or 4 ? null : CompileTiers(districtTiers, Districts);
            deniedPartners = CompileDenials(buy ? rule.BuyDeniedPartners : rule.SellDeniedPartners, Actors);
            deniedDistricts = CompileDenials(buy ? rule.BuyDeniedDistricts : rule.SellDeniedDistricts, Districts);
        }

        internal int Rank(Entity other, Entity property, bool waiting)
        {
            if (mode == 4 || (buySource != 0 || mode is 1 or 2 or 3) && (em.HasComponent<OutsideConnection>(other) ||
                    property != other && em.HasComponent<OutsideConnection>(property)) ||
                buySource == 2 && !HasStorage(other, property) ||
                buySource == 1 && !IsExtractor(other, property) ||
                sellConsumerMode == 2 && !IsConsumer(other, property) || deniedPartners?.Contains(property) == true)
                return -1;

            var district = districts != null || deniedDistricts != null ? District(property) : Entity.Null;
            if (deniedDistricts?.Contains(district) == true)
                return -1;
            int partnerPriority = partners != null && partners.TryGetValue(property, out var partner) ? partner : 0;
            int districtPriority = districts != null && districts.TryGetValue(district, out var region) ? region : 0;
            return TradePreference.Rank(mode, partnerPriority, districtPriority, hasChoices, waiting);
        }

        private static bool HasChoices(string[][] tiers) => tiers.Any(tier => tier.Length != 0);

        private static Dictionary<Entity, int> CompileTiers(string[][] tiers, Dictionary<string, Entity> entities)
        {
            Dictionary<Entity, int> compiled = null;
            for (int i = 0; i < tiers.Length; i++)
                foreach (string key in tiers[i])
                    if (entities.TryGetValue(key, out var entity) && entity != Entity.Null)
                        (compiled ??= new()).TryAdd(entity, Math.Min(5, i + 1));
            return compiled;
        }

        private static HashSet<Entity> CompileDenials(string[] keys, Dictionary<string, Entity> entities)
        {
            HashSet<Entity> compiled = null;
            foreach (string key in keys)
                if (entities.TryGetValue(key, out var entity) && entity != Entity.Null)
                    (compiled ??= new()).Add(entity);
            return compiled;
        }
    }

    private static bool HasStorage(Entity other, Entity property)
    {
        if (other != Entity.Null && em.HasComponent<StorageCompany>(other) ||
            property != Entity.Null && em.HasComponent<CargoTransportStation>(property))
            return true;
        var company = other == property && other != Entity.Null ? UiActors.Company(em, other) : Entity.Null;
        return company != Entity.Null && em.HasComponent<StorageCompany>(company);
    }

    private static bool IsExtractor(Entity other, Entity property)
    {
        if (other == Entity.Null)
            return false;
        if (em.HasComponent<ExtractorCompany>(other))
            return true;
        var company = other == property ? UiActors.Company(em, other) : Entity.Null;
        return company != Entity.Null && em.HasComponent<ExtractorCompany>(company);
    }

    private static bool IsConsumer(Entity other, Entity property)
    {
        if (other == Entity.Null || em.HasComponent<StorageCompany>(other) ||
            em.HasComponent<CargoTransportStation>(property) || em.HasComponent<OutsideConnection>(other) ||
            property != other && em.HasComponent<OutsideConnection>(property))
            return false;
        var company = other == property && !em.HasComponent<ProcessingCompany>(other)
            ? UiActors.Company(em, other) : other;
        return company != Entity.Null && !em.HasComponent<StorageCompany>(company) &&
            em.HasComponent<ProcessingCompany>(company);
    }

    internal static IReadOnlyDictionary<Entity, List<StockRule>> RefillRules => StockRules;
}

internal static class PilotPolicies
{
    public static bool IsReady => BriarRuntime.IsReady;
    public static bool HasRelevantResource(Resource goods) => BriarRuntime.HasRelevantResource(goods);
}
