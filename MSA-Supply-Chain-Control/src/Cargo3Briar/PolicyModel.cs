using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Cargo3.Briar;

internal sealed class PolicyDocument
{
    public int Format { get; set; }
    public string Station { get; set; }
    public string Scope { get; set; }
    public string PolicySource { get; set; }
    public PolicyActor[] Actors { get; set; } = Array.Empty<PolicyActor>();
    public PolicyRule[] Rules { get; set; } = Array.Empty<PolicyRule>();
    public DistrictPolicyRule[] DistrictRules { get; set; } = Array.Empty<DistrictPolicyRule>();
    public bool ShouldSerializeDistrictRules() => DistrictRules is { Length: > 0 };
    public RemovedRule[] Removed { get; set; } = Array.Empty<RemovedRule>();
    public PolicyConflict[] Conflicts { get; set; } = Array.Empty<PolicyConflict>();
    public ProducerOrderSettings ProducerOrders { get; set; }
    public StockOrderRule BaseStock { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool ExportsBaseStock { get; set; }
    public PolicyOptionValues Options { get; set; }

    [JsonIgnore]
    internal bool BaseStockIncluded => Scope == "WholeMap" && (ExportsBaseStock || BaseStock != null);
}

internal sealed class PolicySaveState
{
    public int Format { get; set; } = 1;
    public PolicyDocument Profile { get; set; }
    public PolicyOverrides Overrides { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool SteeringPaused { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public StorageRefillingEntry[] StorageRefilling { get; set; }
}

internal sealed record StorageRefillingEntry(string Owner, string Goods);

internal sealed class PolicyConflict
{
    public string Code { get; set; }
    public string Goods { get; set; }
    public string Message { get; set; }
}

internal sealed class PolicyActor
{
    public string Key { get; set; }
    public string Name { get; set; }
    public string Prefab { get; set; }
    public string District { get; set; }
    public string Kind { get; set; }
    public bool VerifiedSavePosition { get; set; }
    public float X { get; set; }
    public float Z { get; set; }
    public int CompanyTypes { get; set; }
}

internal sealed class PolicyRule
{
    public string Owner { get; set; }
    public string Goods { get; set; }
    public bool BuyConfigured { get; set; }
    public bool SellConfigured { get; set; }
    public bool StockConfigured { get; set; }
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool InheritStock { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public StockOrderOverride StockOverride { get; set; }
    public bool? NativeRefillEligible { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public StockOrderRule NativeStock { get; set; }
    public int? RootStockFields { get; set; }
    public int? LocalStockFields { get; set; }
    public string[] RootGoods { get; set; } = Array.Empty<string>();
    public bool? ProducerInputDisabled { get; set; }
    public bool IndependentFlow { get; set; }
    public bool BalancedFlow { get; set; }
    public int BuyMode { get; set; }
    public int SellMode { get; set; }
    public int BuySource { get; set; }
    public int SellConsumerMode { get; set; }
    public int Minimum { get; set; }
    public int Target { get; set; }
    public int Maximum { get; set; }
    public int SellStart { get; set; }
    public int Reserve { get; set; }
    public int MinBatch { get; set; }
    public int MaxBatch { get; set; }
    public int PreferredWaitMinutes { get; set; }
    public string[][] BuyPartnerTiers { get; set; } = Array.Empty<string[]>();
    public string[][] SellPartnerTiers { get; set; } = Array.Empty<string[]>();
    public string[][] BuyDistrictTiers { get; set; } = Array.Empty<string[]>();
    public string[][] SellDistrictTiers { get; set; } = Array.Empty<string[]>();
    public string[] BuyDeniedPartners { get; set; } = Array.Empty<string>();
    public string[] SellDeniedPartners { get; set; } = Array.Empty<string>();
    public string[] BuyDeniedDistricts { get; set; } = Array.Empty<string>();
    public string[] SellDeniedDistricts { get; set; } = Array.Empty<string>();
    internal PolicyRule Copy() => (PolicyRule)MemberwiseClone();
    [JsonIgnore]
    public bool HasBuyFilter => BuyConfigured && (
        BuyMode is 1 or 2 or 3 or 4 || BuySource != 0 || BuyPartnerTiers.Length != 0 ||
        BuyDistrictTiers.Length != 0 || BuyDeniedPartners.Length != 0 || BuyDeniedDistricts.Length != 0);
    [JsonIgnore]
    public bool HasSellFilter => SellConfigured && (
        SellMode is 1 or 2 or 3 or 4 || SellConsumerMode > 1 || SellPartnerTiers.Length != 0 ||
        SellDistrictTiers.Length != 0 || SellDeniedPartners.Length != 0 || SellDeniedDistricts.Length != 0);
}

internal sealed class PolicyOverrides
{
    public int Format { get; set; } = 1;
    public List<PolicyActor> Actors { get; set; } = new();
    public List<PolicyRule> Rules { get; set; } = new();
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public List<DistrictPolicyRule> DistrictRules { get; set; }
    public List<RemovedRule> Removed { get; set; } = new();
}

internal sealed class DistrictPolicyRule
{
    public string District { get; set; }
    public string Role { get; set; }
    public string Goods { get; set; }
    public DistrictTradeSide Buy { get; set; }
    public DistrictTradeSide Sell { get; set; }
}

internal sealed class DistrictTradeSide
{
    internal const string Inherit = "inherit";
    internal const string Any = "any";
    internal const string Block = "block";
    internal const string Selected = "selected";

    public string Mode { get; set; }
    public string[][] Partners { get; set; } = Array.Empty<string[]>();
}

internal sealed class RemovedRule
{
    public string Owner { get; set; }
    public string Goods { get; set; }
}
