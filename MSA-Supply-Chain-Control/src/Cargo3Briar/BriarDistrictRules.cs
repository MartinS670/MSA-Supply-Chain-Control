using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game.Economy;
using Unity.Entities;

namespace Cargo3.Briar;

internal sealed class DistrictPolicyRowView
{
    public string Role { get; set; }
    public string Goods { get; set; }
    public DistrictTradeSideView Buy { get; set; }
    public DistrictTradeSideView Sell { get; set; }
}

internal sealed class DistrictTradeSideView
{
    public string Mode { get; set; }
    public UiPartner[] Partners { get; set; } = Array.Empty<UiPartner>();
}

internal static partial class BriarRuntime
{
    private static readonly Dictionary<(Entity District, Resource Goods, bool Buy), Dictionary<string, DistrictTrade>>
        DistrictTradeRules = new();
    private static readonly HashSet<Entity> StoragePolicyDistricts = new();

    private sealed class DistrictTrade
    {
        internal PolicyRule Policy { get; }
        internal TradeRule Trade { get; }

        internal DistrictTrade(DistrictTradeSide side, bool buy)
        {
            if (side.Mode == DistrictTradeSide.Inherit)
                return;
            int mode = side.Mode switch
            {
                DistrictTradeSide.Selected => 2,
                DistrictTradeSide.Block => 4,
                _ => 0
            };
            Policy = buy
                ? new PolicyRule { BuyMode = mode, BuyConfigured = true, BuyPartnerTiers = side.Partners }
                : new PolicyRule { SellMode = mode, SellConfigured = true, SellPartnerTiers = side.Partners };
            Trade = mode != 0 ? new TradeRule(Policy, buy) : null;
        }
    }

    private static IReadOnlyList<DistrictPolicyRule> SavedDistrictRules =>
        (IReadOnlyList<DistrictPolicyRule>)local.DistrictRules ?? profile.DistrictRules;

    private static void CompileDistrictRules()
    {
        DistrictTradeRules.Clear();
        StoragePolicyDistricts.Clear();
        var seen = new HashSet<(Entity District, string Role, Resource Goods)>();
        foreach (var row in SavedDistrictRules.OrderBy(row => UsesDistrictIndex(row.District)))
        {
            if (!Districts.TryGetValue(row.District, out var district) || district == Entity.Null ||
                !TryGoods(row.Goods, out var goods) || !ManagesTradeResource(goods) || !seen.Add((district, row.Role, goods)))
                continue;
            AddDistrictTrade(district, row.Role, goods, true, row.Buy);
            AddDistrictTrade(district, row.Role, goods, false, row.Sell);
        }
    }

    private static void AddDistrictTrade(Entity district, string role, Resource goods, bool buy, DistrictTradeSide side)
    {
        if (side == null)
            return;
        if (!DistrictTradeRules.TryGetValue((district, goods, buy), out var byRole))
            DistrictTradeRules.Add((district, goods, buy), byRole = new(StringComparer.Ordinal));
        var trade = new DistrictTrade(side, buy);
        byRole.Add(role, trade);
        if (trade.Policy != null && role is "Cargo" or "Warehouse")
            StoragePolicyDistricts.Add(district);
        if (trade.Trade != null)
        {
            if (goods == Resource.NoResource)
                commonGoods = true;
            else
                affectedGoods |= goods;
        }
    }

    private static DistrictTrade DistrictPolicyFor(Entity owner, Resource goods, bool buy, out string role)
    {
        role = null;
        if (DistrictTradeRules.Count == 0)
            return null;
        var district = District(owner);
        if (district == Entity.Null)
            return null;
        DistrictTradeRules.TryGetValue((district, goods, buy), out var exact);
        DistrictTradeRules.TryGetValue((district, Resource.NoResource, buy), out var fallback);
        if (exact == null && fallback == null)
            return null;
        role = StockRole(owner);
        return AllowedDistrictTrade(SelectDistrictTrade(exact, fallback, role), owner, buy);
    }

    private static DistrictTrade AllowedDistrictTrade(DistrictTrade trade, Entity property, bool buy) =>
        buy && trade?.Policy?.BuyMode == 4 && !UiActors.CargoHasMultipleTradeGoods(em, property) ? null : trade;

    private static DistrictTrade SelectDistrictTrade(Dictionary<string, DistrictTrade> exact,
        Dictionary<string, DistrictTrade> fallback, string role)
    {
        // An explicit Building rule carries a null policy and prevents the wildcard lookup.
        if (exact != null && exact.TryGetValue(role, out var specific))
            return specific;
        return fallback != null && fallback.TryGetValue(role, out var defaultRule) ? defaultRule : null;
    }

    internal static bool HasDistrictTradePolicy(Entity owner, Resource goods, bool buy) =>
        AppliedDistrictPolicy(owner, goods, buy) != null;

    private static PolicyRule AppliedDistrictPolicy(Entity owner, Resource goods, bool buy)
    {
        var district = DistrictPolicyFor(owner, goods, buy, out var role);
        return district?.Policy != null && (UiRegistration.Options?.AppliesTo(role) ?? true) ? district.Policy : null;
    }

    internal static Entity StockPolicyDistrict(Entity property)
    {
        if (StoragePolicyDistricts.Count == 0 || !DiagnosticStages.TradeGateEnabled)
            return Entity.Null;
        var district = District(property);
        return StoragePolicyDistricts.Contains(district) ? district : Entity.Null;
    }

    internal static bool AllowsDistrictStockOrder(Entity district, Entity property, string role, Resource goods,
        bool buy, bool buildingAllows)
    {
        if (district == Entity.Null)
            return buildingAllows;
        DistrictTradeRules.TryGetValue((district, goods, buy), out var exact);
        DistrictTradeRules.TryGetValue((district, Resource.NoResource, buy), out var fallback);
        var policy = AllowedDistrictTrade(SelectDistrictTrade(exact, fallback, role), property, buy)?.Policy;
        if (policy == null)
            return buildingAllows;
        return buy ? policy.BuyMode != 4 && !BuildingProducerInputDisabled(property, goods, EffectiveBuilding(property, goods, true))
            : policy.SellMode != 4;
    }

    internal static DistrictPolicyRowView[] ReadDistrictPolicy(Entity district)
    {
        if (!HasLoadedProfile || !UiActors.Exists(em, district) || !em.HasComponent<Game.Areas.District>(district))
            return Array.Empty<DistrictPolicyRowView>();
        var live = FindDistricts();
        DistrictLabel(district, live);
        return StoredRowsForDistrict(district, live)
            .Select(row => new DistrictPolicyRowView
            {
                Role = row.Role,
                Goods = row.Goods,
                Buy = DistrictSideView(row.Buy),
                Sell = DistrictSideView(row.Sell)
            }).ToArray();
    }

    private static DistrictTradeSideView DistrictSideView(DistrictTradeSide side) => side == null ? null : new()
    {
        Mode = side.Mode,
        Partners = ViewPartners(side.Partners)
    };

    internal static void WriteDistrictPolicy(Entity district, int expectedRevision, DistrictPolicyRowView[] rows)
    {
        if (!HasLoadedProfile || expectedRevision != PolicyRevision)
            throw new InvalidOperationException("Review the district policy again after changing policies.");
        if (!UiActors.Exists(em, district) || !em.HasComponent<Game.Areas.District>(district))
            throw new InvalidOperationException("Select a district.");
        if (rows == null || rows.Length > UiActors.TradingRoles.Length * 128)
            throw new InvalidOperationException("Select valid district policy rows.");
        var live = FindDistricts();
        var label = DistrictLabel(district, live);
        var existing = StoredRowsForDistrict(district, live)
            .ToDictionary(row => (row.Role, row.Goods));
        var next = CopyOverrides(local);
        var pending = new Dictionary<string, Entity>();
        var staged = new List<DistrictPolicyRule>();
        var seen = new HashSet<(string, string)>();
        foreach (var row in rows)
        {
            if (row == null || !UiActors.TradingRoles.Contains(row.Role) || !CanonicalGoods(row.Goods) ||
                !seen.Add((row.Role, row.Goods)) || row.Buy == null && row.Sell == null)
                throw new InvalidOperationException("A district rule has an invalid or duplicate business type and resource.");
            existing.TryGetValue((row.Role, row.Goods), out var old);
            staged.Add(new DistrictPolicyRule
            {
                District = label,
                Role = row.Role,
                Goods = row.Goods,
                Buy = StageSide(row.Buy, old?.Buy, row.Role == "Cargo"),
                Sell = StageSide(row.Sell, old?.Sell, true)
            });
        }
        next.DistrictRules = SavedDistrictRules.Where(row => !live.TryGetValue(row.District, out var owner) || owner != district)
            .Concat(staged).ToList();
        ApplyOverrides(next, pending);

        DistrictTradeSide StageSide(DistrictTradeSideView edit, DistrictTradeSide previous, bool mayBlock)
        {
            if (edit == null)
                return null;
            if (edit.Mode is not (DistrictTradeSide.Inherit or DistrictTradeSide.Any or DistrictTradeSide.Block or
                DistrictTradeSide.Selected) || edit.Mode == DistrictTradeSide.Block && !mayBlock ||
                edit.Partners == null || edit.Partners.Length > 1024)
                throw new InvalidOperationException("Choose a valid trade rule.");
            if (edit.Mode != DistrictTradeSide.Selected)
                return new DistrictTradeSide { Mode = edit.Mode };
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (edit.Partners.Length == 0 || edit.Partners.Any(partner => partner == null ||
                string.IsNullOrEmpty(partner.Id) || !ids.Add(partner.Id) || partner.Priority is < 1 or > 5))
                throw new InvalidOperationException("Select valid trading partners.");
            return new DistrictTradeSide
            {
                Mode = edit.Mode,
                Partners = MakeTiers(edit.Partners, entity =>
                {
                    var target = UiActors.Property(em, entity);
                    if (!UiActors.TradingRoles.Contains(UiActors.Role(em, target)))
                        throw new InvalidOperationException("A selected trading partner no longer exists.");
                    return KeyFor(target, next, pending);
                }, previous?.Partners)
            };
        }
    }

    private static IEnumerable<DistrictPolicyRule> StoredRowsForDistrict(Entity district, Dictionary<string, Entity> live) =>
        SavedDistrictRules.Where(row => live.TryGetValue(row.District, out var owner) && owner == district)
            .OrderBy(row => UsesDistrictIndex(row.District)).GroupBy(row => (row.Role, row.Goods)).Select(group => group.First());

    private static bool UsesDistrictIndex(string value) =>
        value.StartsWith("@DistrictIndex:", StringComparison.OrdinalIgnoreCase);

    private static void ValidateDistrictRules(IEnumerable<DistrictPolicyRule> rows, HashSet<string> actors = null)
    {
        var keys = new HashSet<(string District, string Role, string Goods)>();
        foreach (var row in rows)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.District) || !UiActors.TradingRoles.Contains(row.Role) ||
                !CanonicalGoods(row.Goods) || !keys.Add((row.District.ToUpperInvariant(), row.Role, row.Goods)) ||
                row.Buy == null && row.Sell == null || !ValidSide(row.Buy, row.Role == "Cargo") || !ValidSide(row.Sell, true) ||
                actors != null && DistrictRulePartners(row).Any(key => !actors.Contains(key)))
                throw new InvalidDataException("A district policy rule is invalid or duplicated.");
        }

        static bool ValidSide(DistrictTradeSide side, bool mayBlock) => side == null ||
            side.Mode == DistrictTradeSide.Selected && side.Partners is { Length: > 0 and <= 5 } &&
            ValidTiers(side.Partners) && side.Partners.Any(tier => tier.Length != 0) ||
            (side.Mode is DistrictTradeSide.Inherit or DistrictTradeSide.Any ||
            side.Mode == DistrictTradeSide.Block && mayBlock) && side.Partners is { Length: 0 };
    }

    private static IEnumerable<string> DistrictRulePartners(DistrictPolicyRule row) =>
        (row.Buy?.Partners ?? Array.Empty<string[]>()).SelectMany(tier => tier)
            .Concat((row.Sell?.Partners ?? Array.Empty<string[]>()).SelectMany(tier => tier));
}
