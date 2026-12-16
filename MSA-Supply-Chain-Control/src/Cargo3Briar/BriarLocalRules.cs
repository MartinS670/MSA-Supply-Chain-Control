using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Game.Economy;
using Game.Objects;
using Unity.Entities;

namespace Cargo3.Briar;

internal static partial class BriarRuntime
{
    internal static UiPolicyView Read(Entity building, string resource)
    {
        if (profile == null || !TryGoods(resource, out var goods))
            return null;
        Entity owner = Property(building);
        var buy = EffectiveBuilding(owner, goods, true);
        var sale = EffectiveBuilding(owner, goods, false);
        var stock = EvaluatedRules.TryGetValue((owner, goods), out var exact) && exact.StockConfigured ? exact : null;
        bool storage = StockRole(owner) is "Cargo" or "Warehouse";
        var refill = storage ? ScheduledStorageVolume(owner, goods)?.NativeStock : null;
        var fields = ReadUiStockRule(storage ? exact : stock);
        return new UiPolicyView
        {
            Source = HasDistrictTradePolicy(owner, goods, true) || HasDistrictTradePolicy(owner, goods, false)
                ? "District policy applies · Building rule shown" : exact == null ? "Building default rule" :
                local.Rules.Any(row => SameOwner(row.Owner, owner) && row.Goods == resource)
                    ? "Local rule" : "Imported rule",
            StockLevels = ReadStockLevels(owner, goods),
            StockConfigured = fields != null,
            StockOverride = exact?.StockOverride,
            BuyMode = DisplayMode(buy, true),
            SellMode = DisplayMode(sale, false),
            BuySource = buy?.BuySource ?? 0,
            SellConsumerMode = sale?.SellConsumerMode ?? 0,
            BuyPartners = ViewPartners(buy?.BuyPartnerTiers),
            SellPartners = ViewPartners(sale?.SellPartnerTiers),
            BuyDistricts = ViewDistricts(buy?.BuyDistrictTiers),
            SellDistricts = ViewDistricts(sale?.SellDistrictTiers),
            BuyDeniedPartners = ViewPartners(GroupDenials(buy?.BuyDeniedPartners)),
            SellDeniedPartners = ViewPartners(GroupDenials(sale?.SellDeniedPartners)),
            BuyDeniedDistricts = ViewDistricts(GroupDenials(buy?.BuyDeniedDistricts)),
            SellDeniedDistricts = ViewDistricts(GroupDenials(sale?.SellDeniedDistricts)),
            MinKg = fields?.MinKg ?? 0,
            TargetKg = fields?.TargetKg ?? 0,
            MaxKg = fields?.MaxKg ?? 0,
            SellStartKg = fields?.SellStartKg ?? 0,
            ReserveKg = fields?.ReserveKg ?? 0,
            MinOrderKg = fields?.MinOrderKg ?? 0,
            MaxOrderKg = fields?.MaxOrderKg ?? 0,
            IndependentFlow = (storage ? exact : stock)?.NativeStock?.IndependentFlow ?? stock?.IndependentFlow ?? false,
            StockMode = refill?.Minimum > 0
                ? refill.BalancedFlow ? "Balanced" : refill.IndependentFlow ? "Independent" : "Legacy" : null,
            PreferredWaitMinutes = (buy?.BuyMode == 5 ? buy : sale?.SellMode == 5 ? sale : exact)?.PreferredWaitMinutes
        };
    }

    internal static bool HasSavedPurchaseRule(Entity owner, string resource) =>
        HasLoadedProfile && TryGoods(resource, out var goods) && Effective(owner, goods, buy: true) != null;

    internal static bool ExistingPurchaseStop(Entity owner, string resource) =>
        HasLoadedProfile && TryGoods(resource, out var goods) && EffectiveBuilding(owner, goods, buy: true)?.BuyMode == 4;

    internal static UiGoodsOverview[] Overview(Entity building, string[] goods)
    {
        if (profile == null)
            return Array.Empty<UiGoodsOverview>();
        var owner = Property(building);
        var rows = new UiGoodsOverview[goods.Length];
        bool storage = StockRole(owner) is "Cargo" or "Warehouse";
        for (int i = 0; i < goods.Length; i++)
        {
            TryGoods(goods[i], out var resource);
            EvaluatedRules.TryGetValue((owner, resource), out var exact);
            var buildingBuy = EffectiveBuilding(owner, resource, true);
            var buildingSell = EffectiveBuilding(owner, resource, false);
            var buy = AppliedDistrictPolicy(owner, resource, true) ?? buildingBuy;
            var sell = AppliedDistrictPolicy(owner, resource, false) ?? buildingSell;
            int buyMode = DisplayMode(buy, true);
            int sellMode = DisplayMode(sell, false);
            var levels = ReadStockLevels(owner, resource);
            var volume = storage && DiagnosticStages.TradeGateEnabled ? VolumeRule(owner, resource) : null;
            rows[i] = new UiGoodsOverview
            {
                Goods = goods[i],
                StockLevels = levels,
                StockRule = ReadUiStockRule(exact),
                TradeRule = TradeCopyView(buildingBuy, buildingSell),
                BuyMode = buyMode,
                SellMode = sellMode,
                MinKg = storage ? levels.MinKg : exact is { StockConfigured: true } ? exact.Minimum : 0,
                TargetKg = storage ? levels.TargetKg : exact is { StockConfigured: true } ? exact.Target : 0,
                MaxKg = volume?.NativeStock is { Valid: true } planned ? UnlimitedAsZero(planned.Maximum) :
                    UnlimitedAsZero(volume?.Maximum ?? levels.MaxKg),
                BuyPartners = buyMode is 1 or 2 or 5 or 6 ? NamesOf(ViewPartners(buy.BuyPartnerTiers)) : null,
                BuyDistricts = buyMode is 1 or 3 or 5 or 6 ? NamesOf(ViewDistricts(buy.BuyDistrictTiers)) : null,
                SellPartners = sellMode is 1 or 2 or 5 or 6 ? NamesOf(ViewPartners(sell.SellPartnerTiers)) : null,
                SellDistricts = sellMode is 1 or 3 or 5 or 6 ? NamesOf(ViewDistricts(sell.SellDistrictTiers)) : null
            };
        }
        return rows;
    }

    internal static bool HasConfiguredStockRule(Entity building, string resource) =>
        TryGoods(resource, out var goods) && EvaluatedRules.TryGetValue((Property(building), goods), out var rule) &&
        (rule.StockConfigured || rule.NativeStock is { Valid: true });

    private static UiStockRule ReadUiStockRule(PolicyRule rule)
    {
        if (rule is { StockConfigured: true })
            return new UiStockRule
            {
                MinKg = rule.Minimum, TargetKg = rule.Target, MaxKg = UnlimitedAsZero(rule.Maximum),
                SellStartKg = rule.SellStart, ReserveKg = rule.Reserve, MinOrderKg = rule.MinBatch,
                MaxOrderKg = UnlimitedAsZero(rule.MaxBatch)
            };
        if (rule?.NativeStock is not { Valid: true } stock)
            return null;
        return new UiStockRule
        {
            MinKg = stock.Minimum, TargetKg = stock.Target, MaxKg = UnlimitedAsZero(stock.Maximum),
            SellStartKg = stock.SellStart, ReserveKg = stock.Reserve, MinOrderKg = stock.MinBatch,
            MaxOrderKg = UnlimitedAsZero(stock.MaxBatch)
        };
    }

    private static UiStockLevels ReadStockLevels(Entity property, Resource goods)
    {
        string role = StockRole(property);
        var planned = PlanStock(property, goods, role);
        if (role is "Cargo" or "Warehouse")
        {
            var saved = planned.Mode == StockOrderSource.SavedRules && DiagnosticStages.SavedStockOrdersEnabled
                ? ScheduledStorageVolume(property, goods)?.NativeStock : null;
            return new UiStockLevels
            {
                Mode = saved != null ? "Tonnes" : "Vanilla", MinKg = saved?.Minimum ?? 0, TargetKg = saved?.Target ?? 0,
                MaxKg = UnlimitedAsZero(saved?.Maximum ?? 0),
                MinOrderKg = planned.Local?.MinOrderKg ?? (planned.MinOrderKg > 0 ? planned.MinOrderKg : saved?.MinBatch ?? 0),
                Local = planned.Local?.MinOrderKg != null
            };
        }
        int minimum = planned.MinimumPercent, target = planned.TargetPercent;
        int minOrder = planned.MinOrderKg;
        bool cargo = planned.Mode == StockOrderSource.Cargo3;
        if (planned.Mode == StockOrderSource.SavedRules && DiagnosticStages.SavedStockOrdersEnabled &&
            ProducerOrders is { } producer && (role == "Industry" && producer.IndustryInputs ||
                role == "Signature" && producer.SignatureInputs))
        {
            cargo = true;
            minimum = planned.Local?.MinPercent ?? (role == "Industry" ? producer.IndustryStartPercent : producer.SignatureStartPercent);
            target = planned.Local?.TargetPercent ?? (role == "Industry" ? producer.IndustryTargetPercent : producer.SignatureTargetPercent);
        }
        return new UiStockLevels
        {
            Mode = cargo ? "Cargo" : "Vanilla", MinPercent = minimum, TargetPercent = target,
            MinOrderKg = minOrder, Local = planned.Local is { Empty: false }
        };
    }

    private static int UnlimitedAsZero(int limit) => limit == int.MaxValue ? 0 : limit;

    private static string[] NamesOf(UiPartner[] references) => references.Select(reference => reference.Name).ToArray();

    private static string[][] GroupDenials(string[] keys) => keys?.Length > 0 ? new[] { keys } : null;

    private static int DisplayMode(PolicyRule rule, bool buy) => rule == null ? 0 : buy
        ? TradePreference.Mode(rule.BuyMode, rule.BuyPartnerTiers.Length != 0 || rule.BuyDistrictTiers.Length != 0)
        : TradePreference.Mode(rule.SellMode, rule.SellPartnerTiers.Length != 0 || rule.SellDistrictTiers.Length != 0);

    private static UiPartner[] ViewPartners(string[][] tiers) =>
        ViewTiers(tiers, key => Actors.TryGetValue(key, out var actor) ? actor : Entity.Null,
            key => profile.Actors.Concat(local.Actors).FirstOrDefault(row => row.Key == key)?.Name ?? key);

    private static UiPartner[] ViewDistricts(string[][] tiers) =>
        ViewTiers(tiers, label => Districts.TryGetValue(label, out var district) ? district : Entity.Null, label => label);

    private static UiPartner[] ViewTiers(string[][] tiers, Func<string, Entity> match, Func<string, string> savedName)
    {
        if (tiers == null || tiers.Length == 0)
            return Array.Empty<UiPartner>();
        var result = new List<UiPartner>();
        for (int i = 0; i < tiers.Length; i++)
        foreach (var key in tiers[i])
        {
            var entity = match(key);
            result.Add(new UiPartner
            {
                Id = entity == Entity.Null ? "~" + key : Id(entity),
                Name = entity == Entity.Null ? savedName(key) + " (missing from the loaded city)" : Name(entity),
                Priority = i + 1
            });
        }
        return result.ToArray();
    }

    private static string Id(Entity value) =>
        value.Index.ToString(CultureInfo.InvariantCulture) + ":" + value.Version.ToString(CultureInfo.InvariantCulture);

    private static Entity ParseId(string input)
    {
        var pieces = (input ?? "").Split(':');
        return pieces.Length == 2 && int.TryParse(pieces[0], out int index) && int.TryParse(pieces[1], out int version)
            ? new Entity { Index = index, Version = version } : Entity.Null;
    }

    internal static bool Write(Entity building, string resource, UiPolicyEdit edit, out string status)
    {
        if (profile == null)
        {
            status = Status;
            return false;
        }
        if (edit == null || !TryGoods(resource, out var goods))
        {
            status = "Select a resource.";
            return false;
        }
        if (edit.BuyMode < 0 || edit.BuyMode > 6 || edit.SellMode < 0 || edit.SellMode > 6 ||
            edit.BuySource is < 0 or > 2 || edit.SellConsumerMode is < 0 or > 2 ||
            edit.PreferredWaitMinutes is < 0 or > 1440 || edit.StockOverride is { Valid: false } ||
            edit.MinKg < 0 || edit.TargetKg < edit.MinKg || edit.MaxKg < 0 ||
            (edit.MaxKg > 0 && edit.MaxKg < edit.TargetKg) || edit.SellStartKg < 0 || edit.ReserveKg < 0 ||
            edit.MinOrderKg < 0 || edit.MaxOrderKg < 0 ||
            (edit.MaxOrderKg > 0 && edit.MaxOrderKg < edit.MinOrderKg))
        {
            status = "Check the stock levels and order limits.";
            return false;
        }

        var previous = local;
        var next = CopyOverrides(previous);
        var pending = new Dictionary<string, Entity>();
        Dictionary<string, Entity> liveDistricts = null;
        string matchDistrict(Entity district) => DistrictLabel(district, liveDistricts ??= FindDistricts());
        try
        {
            var property = Property(building);
            string owner = KeyFor(property, next, pending);
            EvaluatedRules.TryGetValue((property, goods), out var old);
            var oldBuy = EffectiveBuilding(property, goods, true);
            var oldSell = EffectiveBuilding(property, goods, false);
            bool stockChanged = edit.MinKg != (old?.Minimum ?? 0) || edit.TargetKg != (old?.Target ?? 0) ||
                UnlimitedAsZero(edit.MaxKg) != UnlimitedAsZero(old?.Maximum ?? 0) || edit.SellStartKg != (old?.SellStart ?? 0) ||
                edit.ReserveKg != (old?.Reserve ?? 0) || edit.MinOrderKg != (old?.MinBatch ?? 0) ||
                UnlimitedAsZero(edit.MaxOrderKg) != UnlimitedAsZero(old?.MaxBatch ?? 0) ||
                edit.IndependentFlow != (old?.NativeStock?.IndependentFlow ?? old?.IndependentFlow ?? false);
            bool storage = StockRole(property) is "Cargo" or "Warehouse";
            var inheritedRefill = storage && stockChanged ? ScheduledStorageVolume(property, goods)?.NativeStock : null;
            bool newRefill = storage && IsNewLocalRefill(edit, old, inheritedRefill);
            PolicyRule rule = new()
            {
                Owner = owner,
                Goods = resource,
                BuyConfigured = true,
                SellConfigured = true,
                StockConfigured = edit.MinKg > 0 || edit.TargetKg > 0 || edit.MaxKg > 0 ||
                    edit.SellStartKg > 0 || edit.ReserveKg > 0 || edit.MinOrderKg > 0 || edit.MaxOrderKg > 0 ||
                    !stockChanged && old?.StockConfigured == true,
                InheritStock = old?.InheritStock == true,
                NativeRefillEligible = (edit.MinKg != old?.Minimum || edit.TargetKg != old?.Target) &&
                    edit.MinKg > 0 && edit.TargetKg >= edit.MinKg ? true : old?.NativeRefillEligible,
                NativeStock = stockChanged ? null : old?.NativeStock,
                StockOverride = edit.StockOverride is { Empty: true } ? null : edit.StockOverride ?? old?.StockOverride,
                RootStockFields = old?.RootStockFields,
                LocalStockFields = stockChanged ? null : old?.LocalStockFields,
                RootGoods = old?.RootGoods ?? Array.Empty<string>(),
                ProducerInputDisabled = old?.ProducerInputDisabled,
                BuyMode = edit.BuyMode,
                SellMode = edit.SellMode,
                Minimum = edit.MinKg,
                Target = edit.TargetKg,
                Maximum = edit.MaxKg,
                SellStart = edit.SellStartKg,
                Reserve = edit.ReserveKg,
                MinBatch = edit.MinOrderKg,
                MaxBatch = edit.MaxOrderKg,
                IndependentFlow = newRefill || edit.IndependentFlow,
                BalancedFlow = newRefill || (old?.NativeStock?.BalancedFlow ?? old?.BalancedFlow ?? inheritedRefill?.BalancedFlow ?? false),
                BuySource = edit.BuySource ?? oldBuy?.BuySource ?? 0,
                SellConsumerMode = edit.SellConsumerMode ?? oldSell?.SellConsumerMode ?? 0,
                PreferredWaitMinutes = edit.PreferredWaitMinutes ?? old?.PreferredWaitMinutes ?? 60,
                BuyDeniedPartners = MakeDenials(edit.BuyDeniedPartners, actor => KeyFor(Property(actor), next, pending),
                    oldBuy?.BuyDeniedPartners),
                SellDeniedPartners = MakeDenials(edit.SellDeniedPartners, actor => KeyFor(Property(actor), next, pending),
                    oldSell?.SellDeniedPartners),
                BuyDeniedDistricts = MakeDenials(edit.BuyDeniedDistricts, matchDistrict, oldBuy?.BuyDeniedDistricts),
                SellDeniedDistricts = MakeDenials(edit.SellDeniedDistricts, matchDistrict, oldSell?.SellDeniedDistricts),
                BuyPartnerTiers = edit.BuyMode == 0 ? Array.Empty<string[]>() : MakeTiers(edit.BuyPartners,
                    actor => KeyFor(Property(actor), next, pending), oldBuy?.BuyPartnerTiers),
                SellPartnerTiers = edit.SellMode == 0 ? Array.Empty<string[]>() : MakeTiers(edit.SellPartners,
                    actor => KeyFor(Property(actor), next, pending), oldSell?.SellPartnerTiers),
                BuyDistrictTiers = edit.BuyMode == 0 ? Array.Empty<string[]>() :
                    MakeTiers(edit.BuyDistricts, matchDistrict, oldBuy?.BuyDistrictTiers),
                SellDistrictTiers = edit.SellMode == 0 ? Array.Empty<string[]>() :
                    MakeTiers(edit.SellDistricts, matchDistrict, oldSell?.SellDistrictTiers)
            };
            next.Rules.RemoveAll(row => SameOwner(row.Owner, property) && row.Goods == resource);
            next.Removed.RemoveAll(row => SameOwner(row.Owner, property) && row.Goods == resource);
            next.Rules.Add(rule);
        }
        catch (Exception error)
        {
            status = error.Message;
            return false;
        }

        ApplyOverrides(next, pending);
        status = IsExportReplay ? "Rule applied for this test run." : "Rule applied. Save the game to keep it.";
        return true;
    }

    internal static bool Clear(Entity building, string resource, out string status)
    {
        if (profile == null || !UiActors.Exists(em, building) ||
            !TryGoods(resource, out var goods) || goods == Resource.NoResource)
        {
            status = "Select a building and resource.";
            return false;
        }
        var property = Property(building);
        EvaluatedRules.TryGetValue((property, Resource.NoResource), out var fallback);
        if (!EvaluatedRules.ContainsKey((property, goods)) && fallback == null)
        {
            status = "This resource has no building rule to reset.";
            return false;
        }
        var next = CopyOverrides(local);
        var pending = new Dictionary<string, Entity>();
        string owner = KeyFor(property, next, pending);
        var replacement = BuildResourceReset(owner, resource, fallback);
        CommitImported(next, pending, new() { [(property, resource)] = (owner, replacement) });
        status = IsExportReplay ? "Resource rule reset for this test run." : "Resource rule reset. Save the game to keep it.";
        return true;
    }

    private static PolicyRule BuildResourceReset(string owner, string resource, PolicyRule fallback)
    {
        if (fallback == null)
            return null;
        // A neutral exact rule masks a wildcard on this resource only.
        return new PolicyRule
        {
            Owner = owner,
            Goods = resource,
            BuyConfigured = true,
            SellConfigured = true,
            NativeRefillEligible = ResolveScheduledStock(fallback)?.NativeStock is { Valid: true } &&
                (fallback.RootGoods is not { Length: > 0 } restricted || restricted.Contains(resource, StringComparer.Ordinal))
                ? false : null
        };
    }

    private static bool IsNewLocalRefill(UiPolicyEdit edit, PolicyRule earlier, StockOrderRule inherited) =>
        edit.MinKg > 0 && edit.TargetKg >= edit.MinKg &&
        earlier?.Minimum is null or <= 0 && earlier?.NativeStock?.Minimum is null or <= 0 &&
        inherited?.Minimum is null or <= 0;

    internal static bool ClearBuilding(Entity building, out string status)
    {
        if (profile == null || !UiActors.Exists(em, building))
        {
            status = "Select a building.";
            return false;
        }
        var property = Property(building);
        var rules = EvaluatedRules.Where(entry => entry.Key.Owner == property)
            .Select(entry => entry.Value.Goods).ToArray();
        if (rules.Length == 0)
        {
            status = "This building has no Cargo 3 rules to reset.";
            return false;
        }
        var next = CopyOverrides(local);
        var pending = new Dictionary<string, Entity>();
        string owner = KeyFor(property, next, pending);
        var removals = rules.ToDictionary(goods => (property, goods), _ => (owner, (PolicyRule)null));
        CommitImported(next, pending, removals);
        status = IsExportReplay ? "Building rules reset for this test run." : "Building rules reset. Save the game to keep it.";
        return true;
    }

    internal static bool WriteBatch(Entity building, string[] resources, UiPolicyPatch edit, out string status) =>
        WriteResourceEdits(building, resources, edit, scoped: false, out status);

    internal static bool WriteScoped(Entity building, string[] resources, UiPolicyPatch edit, out string status) =>
        WriteResourceEdits(building, resources, edit, scoped: true, out status);

    private static bool WriteResourceEdits(Entity building, string[] resources, UiPolicyPatch edit, bool scoped,
        out string status)
    {
        if (profile == null)
        {
            status = Status;
            return false;
        }

        var next = CopyOverrides(local);
        var pending = new Dictionary<string, Entity>();
        var changed = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, Entity> liveDistricts = null;
        string MatchDistrict(Entity entity) => DistrictLabel(entity, liveDistricts ??= FindDistricts());
        string MatchPartner(Entity entity) => KeyFor(Property(entity), next, pending);
        string[][] PartnerTiers(UiPartner[] list, string[][] previous) => MakeTiers(list, MatchPartner, previous);
        string[][] DistrictTiers(UiPartner[] list, string[][] previous) => MakeTiers(list, MatchDistrict, previous);

        try
        {
            var property = Property(building);
            string owner = KeyFor(property, next, pending);
            var staged = new List<PolicyRule>(resources.Length);
            foreach (string resource in resources)
            {
                if (!TryGoods(resource, out var goods) || goods == Resource.NoResource || !changed.Add(resource))
                {
                    status = "Select different resources at this building.";
                    return false;
                }

                EvaluatedRules.TryGetValue((property, goods), out var old);
                var rule = old?.Copy() ?? new PolicyRule
                {
                    PreferredWaitMinutes = 60, InheritStock = scoped && !edit.ChangesStorageStock
                };
                rule.Owner = owner;
                rule.Goods = resource;
                if ((edit.ChangesBuy || edit.ChangesSell) && !edit.TryApplyTrade(rule,
                    edit.ChangesBuy ? EffectiveBuilding(property, goods, true) : null,
                    edit.ChangesSell ? EffectiveBuilding(property, goods, false) : null, PartnerTiers, DistrictTiers))
                {
                    status = $"{resource} needs a trading partner or district for its selected policy.";
                    return false;
                }

                if (edit.ChangesStock && !ApplyUiStockPatch(property, goods, old, rule, edit, scoped))
                {
                    status = $"Check the stock levels and order limits for {resource}.";
                    return false;
                }
                staged.Add(rule);
            }

            next.Rules.RemoveAll(row => SameOwner(row.Owner, property) && changed.Contains(row.Goods));
            next.Removed.RemoveAll(row => SameOwner(row.Owner, property) && changed.Contains(row.Goods));
            next.Rules.AddRange(staged);
        }
        catch (Exception error)
        {
            status = error.Message;
            return false;
        }

        ApplyOverrides(next, pending);
        status = IsExportReplay ? $"Updated {resources.Length} resources for this test run." :
            $"Updated {resources.Length} resources. Save the game to keep the changes.";
        return true;
    }

    private static bool ApplyUiStockPatch(Entity property, Resource goods, PolicyRule old, PolicyRule rule,
        UiPolicyPatch edit, bool scoped)
    {
        if (edit.StockOverride != null)
            return edit.TryApplyCompanyStock(rule, ReadStockLevels(property, goods));

        var current = ScheduledStorageVolume(property, goods)?.NativeStock ?? ResolveScheduledStock(old)?.NativeStock;
        bool inactiveStockPlanner = scoped && old is { NativeRefillEligible: false, NativeStock: null };
        if (inactiveStockPlanner && current == null && old.StockConfigured)
        {
            // Use the existing volume fields as defaults for this edit without enabling the planner.
            var storedTerms = old.Copy();
            storedTerms.NativeRefillEligible = null;
            current = ResolveScheduledStock(storedTerms)?.NativeStock;
        }
        if (!edit.TryApplyStock(rule, current))
            return false;
        if (inactiveStockPlanner && rule.NativeRefillEligible != true)
            rule.NativeStock = null;
        return true;
    }

    private static bool SameOwner(string key, Entity property) =>
        Actors.TryGetValue(key, out var entity) && entity == property;

    private static PolicyOverrides CopyOverrides(PolicyOverrides values) => new()
    {
        Actors = new List<PolicyActor>(values.Actors),
        Rules = new List<PolicyRule>(values.Rules),
        DistrictRules = values.DistrictRules == null ? null : new List<DistrictPolicyRule>(values.DistrictRules),
        Removed = new List<RemovedRule>(values.Removed)
    };

    private static void ApplyOverrides(PolicyOverrides next, Dictionary<string, Entity> pending = null)
    {
        if (pending != null)
            foreach (var pair in pending)
            {
                Actors[pair.Key] = pair.Value;
                ActorKeys[pair.Value] = pair.Key;
            }
        local = next;
        LoadDistricts();
        Rebuild();
        if (IsExportReplay)
            DiagnosticStages.Mark("EXPORT_TEST_RULE_EDITED", "A session-only change was applied to the export profile.");
    }

    private static string KeyFor(Entity building, PolicyOverrides next, Dictionary<string, Entity> pending)
    {
        if (ActorKeys.TryGetValue(building, out var existing))
            return existing;
        foreach (var item in pending)
            if (item.Value == building)
                return item.Key;
        if (!UiActors.Exists(em, building) || !em.HasComponent<Transform>(building))
            throw new InvalidOperationException("Could not identify the building.");
        var prefab = PrefabName(building);
        if (prefab.Length == 0)
            throw new InvalidOperationException("Could not identify the building type.");
        var position = em.GetComponentData<Transform>(building).m_Position;
        string key = "local-" + Guid.NewGuid().ToString("N");
        next.Actors.Add(new PolicyActor
        {
            Key = key,
            Name = Name(building),
            Prefab = prefab,
            Kind = UiActors.Role(em, building),
            X = position.x,
            Z = position.z
        });
        pending.Add(key, building);
        return key;
    }

    private static string DistrictLabel(Entity district) => DistrictLabel(district, FindDistricts());

    private static string DistrictLabel(Entity district, Dictionary<string, Entity> districts)
    {
        string label = Name(district);
        if (label.Length == 0 || !districts.TryGetValue(label, out var known) || known != district)
            throw new InvalidOperationException("The district needs a unique name.");
        return label;
    }

    private static string[][] MakeTiers(UiPartner[] rows, Func<Entity, string> key, string[][] previous)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string SavedOrCurrent(UiPartner row)
        {
            if (!string.IsNullOrEmpty(row.Id) && row.Id[0] == '~')
            {
                string saved = row.Id.Substring(1);
                if (previous == null || !previous.Any(tier => tier.Contains(saved)))
                    throw new InvalidOperationException("The missing trading partner belongs to another rule.");
                return saved;
            }
            return key(ParseId(row.Id));
        }
        var groups = (rows ?? Array.Empty<UiPartner>()).OrderBy(row => row.Priority).GroupBy(row => row.Priority)
            .ToDictionary(group => group.Key, group => group.Select(SavedOrCurrent).Where(seen.Add).ToArray());
        return groups.Count == 0 ? Array.Empty<string[]>() : Enumerable.Range(1, groups.Keys.Max())
            .Select(priority => groups.TryGetValue(priority, out var members) ? members : Array.Empty<string>()).ToArray();
    }

    private static string[] MakeDenials(UiPartner[] rows, Func<Entity, string> key, string[] previous) =>
        rows == null ? previous ?? Array.Empty<string>() : MakeTiers(rows, key, GroupDenials(previous))
            .SelectMany(tier => tier).ToArray();
}
