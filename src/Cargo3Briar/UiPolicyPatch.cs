using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Cargo3.Briar;

// Null means the operator did not edit this field. Zero and empty lists are edits.
internal sealed class UiPolicyPatch
{
    public int? BuyMode { get; set; }
    public int? SellMode { get; set; }
    public int? BuySource { get; set; }
    public int? SellConsumerMode { get; set; }
    public UiPartner[] BuyPartners { get; set; }
    public UiPartner[] SellPartners { get; set; }
    public UiPartner[] BuyDistricts { get; set; }
    public UiPartner[] SellDistricts { get; set; }
    public UiPartner[] BuyDeniedPartners { get; set; }
    public UiPartner[] SellDeniedPartners { get; set; }
    public UiPartner[] BuyDeniedDistricts { get; set; }
    public UiPartner[] SellDeniedDistricts { get; set; }
    public int? MinKg { get; set; }
    public int? TargetKg { get; set; }
    public int? MaxKg { get; set; }
    public int? SellStartKg { get; set; }
    public int? ReserveKg { get; set; }
    public int? MinOrderKg { get; set; }
    public int? MaxOrderKg { get; set; }
    public bool? IndependentFlow { get; set; }
    public StockOrderOverride StockOverride { get; set; }

    internal bool ChangesBuy => BuyMode.HasValue || BuySource.HasValue || BuyPartners != null ||
        BuyDistricts != null || BuyDeniedPartners != null || BuyDeniedDistricts != null;
    internal bool ChangesSell => SellMode.HasValue || SellConsumerMode.HasValue || SellPartners != null ||
        SellDistricts != null || SellDeniedPartners != null || SellDeniedDistricts != null;
    internal bool ChangesStock => ChangesStorageStock || StockOverride != null;
    internal bool ChangesStorageStock => MinKg.HasValue || TargetKg.HasValue || MaxKg.HasValue ||
        SellStartKg.HasValue || ReserveKg.HasValue || MinOrderKg.HasValue || MaxOrderKg.HasValue ||
        IndependentFlow.HasValue;

    internal IEnumerable<UiPartner[]> PartnerLists => Present(BuyPartners, SellPartners,
        BuyDeniedPartners, SellDeniedPartners);
    internal IEnumerable<UiPartner[]> DistrictLists => Present(BuyDistricts, SellDistricts,
        BuyDeniedDistricts, SellDeniedDistricts);

    private static IEnumerable<UiPartner[]> Present(params UiPartner[][] lists)
    {
        foreach (var list in lists)
            if (list != null)
                yield return list;
    }

    internal static UiPolicyPatch Parse(JObject fields, JsonSerializer serializer)
    {
        if (fields == null || !fields.HasValues)
            return null;
        foreach (var field in fields.Properties())
        {
            if (field.Name == "stockOverride")
            {
                if (field.Value is not JObject stock || stock.Properties().Any(entry =>
                    entry.Name is not ("minPercent" or "targetPercent" or "minOrderKg") ||
                    entry.Value.Type != JTokenType.Integer))
                    return null;
                continue;
            }
            var kind = field.Name switch
            {
                "buyMode" or "sellMode" or "buySource" or "sellConsumerMode" or
                "minKg" or "targetKg" or "maxKg" or "sellStartKg" or "reserveKg" or
                "minOrderKg" or "maxOrderKg" => JTokenType.Integer,
                "buyPartners" or "sellPartners" or "buyDistricts" or "sellDistricts" or
                "buyDeniedPartners" or "sellDeniedPartners" or "buyDeniedDistricts" or
                "sellDeniedDistricts" => JTokenType.Array,
                "independentFlow" => JTokenType.Boolean,
                _ => JTokenType.None
            };
            if (kind == JTokenType.None || kind != field.Value.Type)
                return null;
        }

        var patch = fields.ToObject<UiPolicyPatch>(serializer);
        return patch.BuyMode is < 0 or > 6 || patch.SellMode is < 0 or > 6 ||
            patch.BuySource is < 0 or > 2 || patch.SellConsumerMode is < 0 or > 2 ||
            patch.StockOverride is { Valid: false } ||
            patch.MinKg is < 0 || patch.TargetKg is < 0 || patch.MaxKg is < 0 || patch.SellStartKg is < 0 ||
            patch.ReserveKg is < 0 || patch.MinOrderKg is < 0 || patch.MaxOrderKg is < 0 ? null : patch;
    }

    internal bool TryApplyTrade(PolicyRule rule, PolicyRule buy, PolicyRule sell,
        Func<UiPartner[], string[][], string[][]> partners, Func<UiPartner[], string[][], string[][]> districts)
    {
        if (ChangesBuy)
        {
            rule.BuyConfigured = true;
            rule.BuyMode = BuyMode ?? buy?.BuyMode ?? 0;
            rule.BuySource = BuySource ?? buy?.BuySource ?? 0;
            rule.BuyPartnerTiers = ChangeTiers(BuyMode, BuyPartners, buy?.BuyPartnerTiers, partners);
            rule.BuyDistrictTiers = ChangeTiers(BuyMode, BuyDistricts, buy?.BuyDistrictTiers, districts);
            rule.BuyDeniedPartners = ChangeDenials(BuyDeniedPartners, buy?.BuyDeniedPartners, partners);
            rule.BuyDeniedDistricts = ChangeDenials(BuyDeniedDistricts, buy?.BuyDeniedDistricts, districts);
            if (!HasTargets(rule.BuyMode, rule.BuyPartnerTiers, rule.BuyDistrictTiers))
                return false;
        }
        if (ChangesSell)
        {
            rule.SellConfigured = true;
            rule.SellMode = SellMode ?? sell?.SellMode ?? 0;
            rule.SellConsumerMode = SellConsumerMode ?? sell?.SellConsumerMode ?? 0;
            rule.SellPartnerTiers = ChangeTiers(SellMode, SellPartners, sell?.SellPartnerTiers, partners);
            rule.SellDistrictTiers = ChangeTiers(SellMode, SellDistricts, sell?.SellDistrictTiers, districts);
            rule.SellDeniedPartners = ChangeDenials(SellDeniedPartners, sell?.SellDeniedPartners, partners);
            rule.SellDeniedDistricts = ChangeDenials(SellDeniedDistricts, sell?.SellDeniedDistricts, districts);
            if (!HasTargets(rule.SellMode, rule.SellPartnerTiers, rule.SellDistrictTiers))
                return false;
        }
        return true;
    }

    private static string[][] ChangeTiers(int? mode, UiPartner[] rows, string[][] previous,
        Func<UiPartner[], string[][], string[][]> convert)
    {
        // As in the single-resource editor, explicitly returning to normal trade clears preferred lists.
        // A saved mode of zero with preferred lists otherwise means legacy preference.
        return mode == 0 ? Array.Empty<string[]>() :
            rows == null ? previous ?? Array.Empty<string[]>() : convert(rows, previous);
    }

    private static string[] ChangeDenials(UiPartner[] rows, string[] previous,
        Func<UiPartner[], string[][], string[][]> convert) => rows == null ? previous ?? Array.Empty<string>() :
        convert(rows, previous?.Length > 0 ? new[] { previous } : null).SelectMany(tier => tier).ToArray();

    private static bool HasTargets(int mode, string[][] partners, string[][] districts) => mode switch
    {
        1 or 5 => HasMembers(partners) || HasMembers(districts),
        2 => HasMembers(partners),
        3 => HasMembers(districts),
        _ => true
    };

    private static bool HasMembers(string[][] tiers) => tiers.Any(tier => tier.Length != 0);

    internal bool TryApplyCompanyStock(PolicyRule rule, UiStockLevels current)
    {
        if (StockOverride.Empty)
        {
            rule.StockOverride = null;
            return true;
        }
        bool editsPercent = StockOverride.MinPercent.HasValue || StockOverride.TargetPercent.HasValue;
        if (editsPercent && (current.Mode != "Cargo" ||
            (StockOverride.MinPercent ?? current.MinPercent) > (StockOverride.TargetPercent ?? current.TargetPercent)))
            return false;

        var merged = new StockOrderOverride
        {
            MinPercent = StockOverride.MinPercent ?? rule.StockOverride?.MinPercent,
            TargetPercent = StockOverride.TargetPercent ?? rule.StockOverride?.TargetPercent,
            MinOrderKg = StockOverride.MinOrderKg ?? rule.StockOverride?.MinOrderKg
        };
        if (!merged.Valid)
            return false;
        rule.StockOverride = merged;
        return true;
    }

    internal bool TryApplyStock(PolicyRule rule, StockOrderRule previous)
    {
        bool newBalancedRefill = previous == null && !rule.StockConfigured && !IndependentFlow.HasValue &&
            MinKg is > 0 && TargetKg is > 0;
        previous ??= new StockOrderRule { Maximum = int.MaxValue, MinBatch = 1, MaxBatch = int.MaxValue };
        var stock = new StockOrderRule
        {
            Minimum = MinKg ?? previous.Minimum,
            Target = TargetKg ?? previous.Target,
            Maximum = MaximumOrExisting(MaxKg, previous.Maximum),
            SellStart = SellStartKg ?? previous.SellStart,
            Reserve = ReserveKg ?? previous.Reserve,
            MinBatch = MinOrderKg.HasValue ? Math.Max(1, MinOrderKg.Value) : previous.MinBatch,
            MaxBatch = MaximumOrExisting(MaxOrderKg, previous.MaxBatch),
            IndependentFlow = IndependentFlow ?? (previous.IndependentFlow || newBalancedRefill),
            BalancedFlow = previous.BalancedFlow || newBalancedRefill,
            Refilling = previous.Refilling
        };
        if (!stock.Valid)
            return false;

        // Keep the ton fields and the native scheduled-volume representation in sync.
        rule.Minimum = MinKg ?? (rule.StockConfigured ? rule.Minimum : stock.Minimum);
        rule.Target = TargetKg ?? (rule.StockConfigured ? rule.Target : stock.Target);
        rule.Maximum = MaxKg ?? (rule.StockConfigured ? rule.Maximum : ZeroIfUnlimited(stock.Maximum));
        rule.SellStart = SellStartKg ?? (rule.StockConfigured ? rule.SellStart : stock.SellStart);
        rule.Reserve = ReserveKg ?? (rule.StockConfigured ? rule.Reserve : stock.Reserve);
        rule.MinBatch = MinOrderKg ?? (rule.StockConfigured ? rule.MinBatch : stock.MinBatch);
        rule.MaxBatch = MaxOrderKg ?? (rule.StockConfigured ? rule.MaxBatch : ZeroIfUnlimited(stock.MaxBatch));
        rule.IndependentFlow = IndependentFlow ?? (rule.StockConfigured ? rule.IndependentFlow : stock.IndependentFlow);
        rule.BalancedFlow = stock.BalancedFlow;
        rule.StockConfigured = true;
        rule.NativeStock = stock;
        if ((MinKg.HasValue || TargetKg.HasValue) && stock.Minimum > 0)
            rule.NativeRefillEligible = true;

        if (MinOrderKg.HasValue && rule.StockOverride?.MinOrderKg != null)
        {
            var remaining = new StockOrderOverride
            {
                MinPercent = rule.StockOverride.MinPercent,
                TargetPercent = rule.StockOverride.TargetPercent
            };
            rule.StockOverride = remaining.Empty ? null : remaining;
        }
        return true;
    }

    private static int MaximumOrExisting(int? value, int previous) =>
        value == 0 ? int.MaxValue : value ?? previous;

    private static int ZeroIfUnlimited(int value) => value == int.MaxValue ? 0 : value;
}
