using System;
using System.Collections.Generic;
using System.Linq;
using Game.Economy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Entities;

namespace Cargo3.Briar;

internal static partial class BriarRuntime
{
    internal static bool HasCopyableTrade(Entity source, string resource) =>
        HasLoadedProfile && TryGoods(resource, out var goods) && goods != Resource.NoResource &&
        (EffectiveBuilding(source, goods, true) != null || EffectiveBuilding(source, goods, false) != null);

    internal static UiPolicyView ReadBuildingTradeCopy(Entity source, string resource)
    {
        if (!HasLoadedProfile || !TryGoods(resource, out var goods) || goods == Resource.NoResource)
            return null;
        return TradeCopyView(EffectiveBuilding(source, goods, true), EffectiveBuilding(source, goods, false));
    }

    internal static bool HasCopyableTradeSide(Entity source, string resource, bool buy) =>
        HasLoadedProfile && TryGoods(resource, out var goods) && goods != Resource.NoResource &&
        EffectiveBuilding(source, goods, buy) != null;

    internal static PolicyPreview PreviewBuildingTradeBatch(Entity source, IReadOnlyList<Entity> targets,
        string resource, string direction)
    {
        if (!HasLoadedProfile || !TryGoods(resource, out var goods) || goods == Resource.NoResource)
            throw new InvalidOperationException("Select a trade resource.");
        if (targets.Count == 0 || targets.Contains(source) || targets.Distinct().Count() != targets.Count)
            throw new InvalidOperationException("Select different buildings to receive the rule.");
        if (direction is not ("buy" or "sell" or "both"))
            throw new InvalidOperationException("Select the trade side to copy.");
        bool copyBuy = direction != "sell";
        bool copySell = direction != "buy";

        string CheckBuilding(Entity building)
        {
            string role = UiActors.Role(em, building);
            if (!UiActors.TradingRoles.Contains(role) || !UiActors.Goods(em, building, role).Contains(resource))
                throw new InvalidOperationException("Select a business that trades this resource.");
            return role;
        }

        string sourceRole = CheckBuilding(source);
        var sourceDistrict = District(source);
        string sourceName = Name(source);
        var sourceBuy = copyBuy ? EffectiveBuilding(source, goods, true) : null;
        var sourceSell = copySell ? EffectiveBuilding(source, goods, false) : null;
        if (sourceBuy == null && sourceSell == null)
            throw new InvalidOperationException("The source has no saved rule for the selected trade side and resource.");

        var copied = MergeSelectedBuildingTrade(null, resource, sourceBuy, sourceSell, direction);
        int waitMinutes = CopyWaitMinutes(sourceBuy, sourceSell);
        var partnerIdentities = new Dictionary<string, Entity>(StringComparer.Ordinal);
        foreach (var key in RulePartners(copied).Distinct(StringComparer.Ordinal))
        {
            if (!Actors.TryGetValue(key, out var partner) || !UiActors.Exists(em, partner))
                throw new InvalidOperationException("A trading partner in the source rule is missing.");
            partnerIdentities.Add(key, partner);
        }

        var districtIdentities = new Dictionary<string, Entity>(StringComparer.OrdinalIgnoreCase);
        foreach (var label in RuleDistricts(copied).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Districts.TryGetValue(label, out var district) || !UiActors.Exists(em, district))
                throw new InvalidOperationException("A district in the source rule is missing.");
            districtIdentities.Add(label, district);
        }

        var identities = new List<(Entity Building, string Role, Entity District, string Name)>();
        var preview = new PolicyPreview
        {
            Name = targets.Count == 1 ? Name(targets[0]) : $"{targets.Count} buildings",
            Kind = "building", Revision = PolicyRevision,
            TargetBuildings = targets.Count, TargetRules = targets.Count,
            Actors = Actors,
            Changes = new List<PolicyChange>(),
            ValidateTargets = () =>
            {
                if (CheckBuilding(source) != sourceRole || District(source) != sourceDistrict ||
                    Name(source) != sourceName ||
                    (copyBuy && !ReferenceEquals(EffectiveBuilding(source, goods, true), sourceBuy)) ||
                    (copySell && !ReferenceEquals(EffectiveBuilding(source, goods, false), sourceSell)) ||
                    CopyWaitMinutes(sourceBuy, sourceSell) != waitMinutes)
                    throw new InvalidOperationException("The source building or rule changed. Review the copy again.");
                foreach (var target in identities)
                    if (CheckBuilding(target.Building) != target.Role || District(target.Building) != target.District ||
                        Name(target.Building) != target.Name || !AllowsCopyTo(target.Building, target.Role))
                        throw new InvalidOperationException("A target building changed. Review the copy again.");
                if (partnerIdentities.Any(row => !UiActors.Exists(em, row.Value) ||
                    !Actors.TryGetValue(row.Key, out var partner) || partner != row.Value))
                    throw new InvalidOperationException("A trading partner changed. Review the copy again.");
                if (districtIdentities.Count != 0)
                    ValidateDistrictIdentities(districtIdentities);
            }
        };

        foreach (var target in targets)
        {
            string targetRole = CheckBuilding(target);
            string targetName = Name(target);
            if (!AllowsCopyTo(target, targetRole))
                throw new InvalidOperationException("No buying can only be copied to a cargo terminal with multiple resources.");
            if (partnerIdentities.ContainsValue(target))
                throw new InvalidOperationException($"{targetName} would become its own trading partner.");
            identities.Add((target, targetRole, District(target), targetName));

            var oldBuy = copyBuy ? EffectiveBuilding(target, goods, true) : null;
            var oldSell = copySell ? EffectiveBuilding(target, goods, false) : null;
            bool changesBuy = copyBuy && !SameCopiedBuildingSide(oldBuy, copied, true);
            bool changesSell = copySell && !SameCopiedBuildingSide(oldSell, copied, false);
            if (!changesBuy && !changesSell)
            {
                preview.SameRules++;
                continue;
            }
            bool conflict = (changesBuy && oldBuy != null) || (changesSell && oldSell != null);
            EvaluatedRules.TryGetValue((target, goods), out var current);
            preview.Changes.Add(new PolicyChange
            {
                Owner = target,
                Rule = MergeSelectedBuildingTrade(current, resource, sourceBuy, sourceSell, direction),
                Conflict = conflict,
                UsesCurrentActorKeys = true
            });
            if (conflict)
                preview.Conflicts++;
            else
                preview.NewRules++;
        }
        return preview;

        bool AllowsCopyTo(Entity target, string role) => sourceBuy?.BuyMode != 4 ||
            (role == "Cargo" && UiActors.Goods(em, target, role).Length > 1);
    }

    private static bool SameCopiedBuildingSide(PolicyRule current, PolicyRule copied, bool buy)
    {
        if (current == null) return false;
        var oldSide = new PolicyRule { Owner = "" };
        var newSide = new PolicyRule { Owner = "" };
        if (buy)
        {
            CopyBuySide(current, oldSide);
            CopyBuySide(copied, newSide);
        }
        else
        {
            CopyBuildingSellSide(current, oldSide);
            CopyBuildingSellSide(copied, newSide);
        }
        var serializer = JsonSerializer.Create(PolicyJson);
        return JToken.DeepEquals(JObject.FromObject(Rekey(oldSide, ExportKey), serializer),
            JObject.FromObject(Rekey(newSide, ExportKey), serializer));
    }

    private static UiPolicyView TradeCopyView(PolicyRule buy, PolicyRule sell)
    {
        if (buy == null && sell == null)
            return null;
        return new UiPolicyView
        {
            BuyMode = DisplayMode(buy, true),
            SellMode = DisplayMode(sell, false),
            BuySource = buy?.BuySource ?? 0,
            SellConsumerMode = sell?.SellConsumerMode ?? 0,
            BuyPartners = ViewPartners(buy?.BuyPartnerTiers),
            SellPartners = ViewPartners(sell?.SellPartnerTiers),
            BuyDistricts = ViewDistricts(buy?.BuyDistrictTiers),
            SellDistricts = ViewDistricts(sell?.SellDistrictTiers),
            BuyDeniedPartners = ViewPartners(GroupDenials(buy?.BuyDeniedPartners)),
            SellDeniedPartners = ViewPartners(GroupDenials(sell?.SellDeniedPartners)),
            BuyDeniedDistricts = ViewDistricts(GroupDenials(buy?.BuyDeniedDistricts)),
            SellDeniedDistricts = ViewDistricts(GroupDenials(sell?.SellDeniedDistricts)),
            PreferredWaitMinutes = CopyWaitMinutes(buy, sell)
        };
    }

    private static int CopyWaitMinutes(PolicyRule buy, PolicyRule sell) =>
        buy?.BuyMode == 5 || sell?.SellMode == 5
            ? Math.Clamp(UiRegistration.Options?.PartnerWaitMinutes ?? UiOptions.CentralPartnerWaitDefault, 1, 1440)
            : 0;

    private static PolicyRule MergeCopiedTrade(PolicyRule current, string resource, PolicyRule buy, PolicyRule sell)
    {
        var rule = current?.Copy() ?? new PolicyRule { Goods = resource, InheritStock = true };
        CopyBuySide(buy ?? new PolicyRule(), rule);
        CopyBuildingSellSide(sell ?? new PolicyRule(), rule);
        return rule;
    }

    private static PolicyRule MergeSelectedBuildingTrade(PolicyRule current, string resource, PolicyRule buy,
        PolicyRule sell, string direction)
    {
        if (direction == "both") return MergeCopiedTrade(current, resource, buy, sell);
        var rule = current?.Copy() ?? new PolicyRule { Goods = resource, InheritStock = true };
        // An unrestricted side is an explicit choice so a target's building-wide trade rule
        // cannot replace what the review shows. The district policy still has its own precedence.
        if (direction == "buy")
            CopyBuySide(buy ?? new PolicyRule(), rule);
        else
            CopyBuildingSellSide(sell ?? new PolicyRule(), rule);
        return rule;
    }

    private static void CopyBuildingSellSide(PolicyRule source, PolicyRule target)
    {
        target.SellConfigured = true;
        target.SellMode = source.SellMode;
        target.SellConsumerMode = source.SellConsumerMode;
        target.SellPartnerTiers = source.SellPartnerTiers;
        target.SellDistrictTiers = source.SellDistrictTiers;
        target.SellDeniedPartners = source.SellDeniedPartners;
        target.SellDeniedDistricts = source.SellDeniedDistricts;
    }
}
