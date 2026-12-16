using System;
using System.Collections.Generic;
using System.Linq;
using Game.Economy;
using Unity.Entities;

namespace Cargo3.Briar;

internal sealed class DistrictCopyPreview
{
    public string Token { get; } = Guid.NewGuid().ToString("N");
    public string Role { get; set; }
    public string Goods { get; set; }
    public DistrictCopyTarget[] Districts { get; set; }

    internal int Revision;
    internal Entity Source;
    internal string SourceGoods;
    internal bool Buy;
    internal DistrictTradeSide Side;
}

internal sealed class DistrictCopyTarget
{
    public string Id { get; set; }
    public string Name { get; set; }
    public int Changes { get; set; }
    public bool Replaces { get; set; }
    public int SpecificRules { get; set; }
    public DistrictTradeSideView Previous { get; set; }

    internal Entity District;
    internal DistrictPolicyRule Row;
}

internal static partial class BriarRuntime
{
    internal static bool HasDistrictCopySourceTrade(Entity source, string resource, bool buy) =>
        HasLoadedProfile && TryGoods(resource, out var goods) && goods != Resource.NoResource &&
        EffectiveBuilding(source, goods, buy) != null;

    internal static DistrictTradeSideView ReadDistrictCopyRule(Entity source, string resource, bool buy) =>
        DistrictSideView(DistrictCopySide(source, resource, buy));

    private static DistrictTradeSide DistrictCopySide(Entity source, string resource, bool buy)
    {
        if (!HasLoadedProfile)
            throw new InvalidOperationException("Load a city first.");
        string role = UiActors.Role(em, source);
        if (!UiActors.TradingRoles.Contains(role) || !TryGoods(resource, out var goods) ||
            goods == Resource.NoResource || !UiActors.Goods(em, source, role).Contains(resource))
            throw new InvalidOperationException("Select a building and a resource it trades.");

        var rule = EffectiveBuilding(source, goods, buy);
        if (rule == null)
            throw new InvalidOperationException(buy ? "The source has no saved buying rule for this resource." :
                "The source has no saved selling rule for this resource.");
        var side = ConvertDistrictCopySide(rule, buy);
        foreach (var key in side.Partners.SelectMany(tier => tier))
        {
            if (!Actors.TryGetValue(key, out var partner) || !UiActors.Exists(em, partner) ||
                !UiActors.TradingRoles.Contains(UiActors.Role(em, partner)))
                throw new InvalidOperationException("A trading partner in the source rule is missing from this city.");
        }
        return RekeySide(side, ExportKey);
    }

    private static DistrictTradeSide ConvertDistrictCopySide(PolicyRule rule, bool buy)
    {
        string[][] partners = buy ? rule.BuyPartnerTiers : rule.SellPartnerTiers;
        string[][] districts = buy ? rule.BuyDistrictTiers : rule.SellDistrictTiers;
        int mode = buy ? rule.BuyMode : rule.SellMode;
        bool hasPartners = partners.Any(tier => tier.Length != 0);
        if (mode == 4)
            return new DistrictTradeSide { Mode = DistrictTradeSide.Block };
        if (mode is 5 or TradePreference.LegacyImmediateFallback || mode == 0 && (hasPartners || districts.Any(tier => tier.Length != 0)))
            throw new InvalidOperationException("District policy cannot copy a preference rule with a fallback or waiting period.");
        if (districts.Any(tier => tier.Length != 0) || mode == 3)
            throw new InvalidOperationException("District policy cannot copy a rule that selects trading districts.");
        if ((buy ? rule.BuySource != 0 : rule.SellConsumerMode == 2) ||
            (buy ? rule.BuyDeniedPartners.Length + rule.BuyDeniedDistricts.Length :
                rule.SellDeniedPartners.Length + rule.SellDeniedDistricts.Length) != 0)
            throw new InvalidOperationException("District policy cannot copy the source rule's trading restrictions.");
        if (mode == 0)
            return new DistrictTradeSide { Mode = DistrictTradeSide.Any };
        if (mode is 1 or 2 && hasPartners)
            return new DistrictTradeSide { Mode = DistrictTradeSide.Selected, Partners = partners };
        throw new InvalidOperationException("District policy cannot copy this trade rule.");
    }

    internal static DistrictCopyPreview PreviewDistrictRuleCopy(Entity source, string sourceGoods, bool buy,
        Entity[] districts, string role, string goods)
    {
        if (districts.Length == 0 || districts.Distinct().Count() != districts.Length)
            throw new InvalidOperationException("Select one or more different districts.");
        if (!UiActors.TradingRoles.Contains(role) || (goods != "*" && goods != sourceGoods))
            throw new InvalidOperationException("Select a building type and the source resource or all goods.");

        var side = DistrictCopySide(source, sourceGoods, buy);
        if (buy && side.Mode == DistrictTradeSide.Block && role != "Cargo")
            throw new InvalidOperationException("No buying can only be copied to cargo terminals.");
        var live = FindDistricts();
        var targets = new DistrictCopyTarget[districts.Length];
        for (int i = 0; i < districts.Length; ++i)
        {
            var district = districts[i];
            if (!UiActors.Exists(em, district) || !em.HasComponent<Game.Areas.District>(district))
                throw new InvalidOperationException("A target district no longer exists.");
            string label = DistrictLabel(district, live);
            targets[i] = PlanDistrictCopy(label, role, goods, buy, side, StoredRowsForDistrict(district, live));
            targets[i].Id = Id(district);
            targets[i].District = district;
        }
        return new DistrictCopyPreview
        {
            Revision = PolicyRevision,
            Source = source,
            SourceGoods = sourceGoods,
            Buy = buy,
            Role = role,
            Goods = goods,
            Side = side,
            Districts = targets
        };
    }

    private static DistrictCopyTarget PlanDistrictCopy(string label, string role, string goods, bool buy,
        DistrictTradeSide side, IEnumerable<DistrictPolicyRule> districtRows)
    {
        var rows = districtRows.Where(row => row.Role == role).ToArray();
        var exact = rows.FirstOrDefault(row => row.Goods == goods);
        DistrictTradeSide Direction(DistrictPolicyRule row) => buy ? row?.Buy : row?.Sell;
        var previous = Direction(exact);
        bool changes = !SameDistrictCopySide(previous, side);
        var previousEffective = previous ?? Direction(rows.FirstOrDefault(row => row.Goods == "*"));
        return new DistrictCopyTarget
        {
            Name = label,
            Changes = changes ? 1 : 0,
            Replaces = changes && previousEffective != null && !SameDistrictCopySide(previousEffective, side),
            Previous = DistrictSideView(previousEffective),
            SpecificRules = goods == "*" ? rows.Count(row => row.Goods != "*" && Direction(row) != null) : 0,
            Row = new DistrictPolicyRule
            {
                District = label,
                Role = role,
                Goods = goods,
                Buy = buy ? side : exact?.Buy,
                Sell = buy ? exact?.Sell : side
            }
        };
    }

    private static bool SameDistrictCopySide(DistrictTradeSide left, DistrictTradeSide right)
    {
        if (left == null || right == null) return left == right;
        if (left.Mode != right.Mode || left.Partners.Length != right.Partners.Length) return false;
        for (int i = 0; i < left.Partners.Length; ++i)
            if (!left.Partners[i].Select(ExportKey).SequenceEqual(right.Partners[i].Select(ExportKey)))
                return false;
        return true;
    }

    internal static int ApplyDistrictRuleCopy(DistrictCopyPreview reviewed)
    {
        if (reviewed == null || !HasLoadedProfile || reviewed.Revision != PolicyRevision)
            throw new InvalidOperationException("Review the copy again after changing policies.");
        var current = PreviewDistrictRuleCopy(reviewed.Source, reviewed.SourceGoods, reviewed.Buy,
            reviewed.Districts.Select(row => row.District).ToArray(), reviewed.Role, reviewed.Goods);
        if (!SameDistrictCopySide(reviewed.Side, current.Side) ||
            current.Districts.Where((row, i) => row.Name != reviewed.Districts[i].Name ||
                row.Changes != reviewed.Districts[i].Changes || row.Replaces != reviewed.Districts[i].Replaces ||
                row.SpecificRules != reviewed.Districts[i].SpecificRules).Any())
            throw new InvalidOperationException("A district or the source rule has changed. Review the copy again.");
        var changes = current.Districts.Where(row => row.Changes > 0).ToDictionary(row => row.District);
        if (changes.Count == 0)
            return 0;
        var live = FindDistricts();
        var next = CopyOverrides(local);
        next.DistrictRules = SavedDistrictRules.Where(row => row.Role != reviewed.Role || row.Goods != reviewed.Goods ||
            !live.TryGetValue(row.District, out var owner) || !changes.ContainsKey(owner))
            .Concat(changes.Values.Select(row => row.Row)).ToList();
        ValidateDistrictRules(next.DistrictRules);
        ApplyOverrides(next);
        return changes.Count;
    }
}
