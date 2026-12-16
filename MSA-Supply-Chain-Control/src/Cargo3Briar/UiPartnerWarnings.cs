#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.UI.Binding;
using Game.Economy;
using Newtonsoft.Json;
using Unity.Entities;

namespace Cargo3.Briar;

public sealed partial class UiEditor
{
    private ValueBinding<string> partnerWarningsPage = null!;

    private void RegisterPartnerWarnings()
    {
        partnerWarningsPage = new ValueBinding<string>(Group, "partnerWarningsPage", "{}");
        AddBinding(partnerWarningsPage);
        AddBinding(new TriggerBinding<string>(Group, "partnerWarnings", ReadPartnerWarnings));
    }

    private void ReadPartnerWarnings(string json)
    {
        if (json == null || json.Length > 90_000 || !UiActors.Exists(EntityManager, building)) return;
        PartnerWarningRequest? request;
        try { request = JsonConvert.DeserializeObject<PartnerWarningRequest>(json, JsonSettings); }
        catch (JsonException) { return; }
        if (request?.Owner != Id(building) || request.Goods != goods || request.Revision != revision ||
            request.WorldSequence != worldSequence || request.Buy is not { Length: <= 1024 } ||
            request.Sell is not { Length: <= 1024 }) return;

        var warnings = new List<object>();
        if (BriarRuntime.IsReady && DiagnosticStages.TradeGateEnabled && BriarRuntime.TryGoods(goods, out var resource))
        {
            ReadSide(request.Buy, buy: true, resource);
            ReadSide(request.Sell, buy: false, resource);
        }
        partnerWarningsPage.Update(JsonConvert.SerializeObject(new { request = json, warnings }, JsonSettings));

        void ReadSide(string[] partners, bool buy, Resource resource)
        {
            var checkedPartners = new HashSet<Entity>();
            foreach (var id in partners)
            {
                if (string.IsNullOrEmpty(id) || !TryEntity(id, out var partner) || !checkedPartners.Add(partner) ||
                    !IsPartner(partner, district: false)) continue;
                var conflict = BriarRuntime.ReadPartnerRuleConflict(building, partner, resource, buy);
                if (conflict == null) continue;
                warnings.Add(new
                {
                    id,
                    name = ToPartner(partner).Name,
                    side = buy ? "sell" : "buy",
                    conflict.Reason,
                    conflict.ExcludedDistrict,
                    conflict.PolicyDistrict,
                    conflict.OnlyPartner
                });
            }
        }
    }

    private sealed class PartnerWarningRequest
    {
        public string Owner { get; set; } = "";
        public string Goods { get; set; } = "";
        public int Revision { get; set; }
        public int WorldSequence { get; set; }
        public string[] Buy { get; set; } = Array.Empty<string>();
        public string[] Sell { get; set; } = Array.Empty<string>();
    }
}

internal static partial class BriarRuntime
{
    internal sealed class PartnerRuleConflict(string reason, string excludedDistrict, string policyDistrict, string onlyPartner = "")
    {
        internal string Reason { get; } = reason;
        internal string ExcludedDistrict { get; } = excludedDistrict;
        internal string PolicyDistrict { get; } = policyDistrict;
        internal string OnlyPartner { get; } = onlyPartner;
    }

    internal static PartnerRuleConflict? ReadPartnerRuleConflict(Entity owner, Entity partner, Resource goods, bool buy)
    {
        bool partnerBuys = !buy;
        var rule = CandidateRule(partner, goods, partnerBuys);
        if (rule == null) return null;

        // Pretend the preference window has ended. A temporary wait does not prevent this trade.
        if (rule.Rank(Actor(owner), owner, waiting: false) >= 0) return null;

        var districtPolicy = AppliedDistrictPolicy(partner, goods, partnerBuys);
        var policy = districtPolicy ?? EffectiveBuilding(partner, goods, partnerBuys);
        string policyDistrict = districtPolicy == null ? "" : Name(District(partner));
        if (rule.RejectsAll) return new PartnerRuleConflict("blocked", "", policyDistrict);

        string onlyPartner = "";
        if (rule.PolicyMode == 2 && policy != null)
        {
            var tiers = partnerBuys ? policy.BuyPartnerTiers : policy.SellPartnerTiers;
            var keys = tiers.SelectMany(tier => tier).Take(2).ToArray();
            if (keys.Length == 1 && Actors.TryGetValue(keys[0], out var allowed) && UiActors.Exists(em, allowed) &&
                rule.Rank(Actor(allowed), allowed, waiting: false) >= 0)
                onlyPartner = Name(allowed);
        }

        var district = District(owner);
        if (district != Entity.Null && policy != null)
        {
            var excluded = partnerBuys ? policy.BuyDeniedDistricts : policy.SellDeniedDistricts;
            var allowed = partnerBuys ? policy.BuyDistrictTiers : policy.SellDistrictTiers;
            var partners = partnerBuys ? policy.BuyPartnerTiers : policy.SellPartnerTiers;
            bool districtOnly = rule.PolicyMode == 3 ||
                rule.PolicyMode == 1 && !Array.Exists(partners, tier => tier.Length != 0);
            bool explicitlyExcluded = Array.Exists(excluded, MatchesDistrict);
            bool absentFromAllowed = districtOnly && !Array.Exists(allowed, tier => Array.Exists(tier, MatchesDistrict));
            if ((explicitlyExcluded || absentFromAllowed) && Name(district) is { Length: > 0 } districtName)
                return new PartnerRuleConflict("district", districtName, policyDistrict);
        }
        return new PartnerRuleConflict("building", "", policyDistrict, onlyPartner);

        bool MatchesDistrict(string key) => Districts.TryGetValue(key, out var candidate) && candidate == district;
        Entity Actor(Entity property)
        {
            var company = UiActors.Company(em, property);
            return company == Entity.Null ? property : company;
        }
    }
}
