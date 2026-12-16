using System;
using Game.Economy;
using Unity.Entities;

namespace Cargo3.Briar;

internal static partial class BriarRuntime
{
    private static int tradeSettingsRevision;
    private static TradeSettings tradeSettings;

    // Options are edited independently of the city policy file. Observe the
    // settings once per active update, then compare just the affected scopes.
    internal static (int Policy, int Options) TradePolicyVersion => (PolicyRevision, tradeSettingsRevision);

    internal static void ObserveTradeSettings()
    {
        var current = new TradeSettings(UiRegistration.Options);
        if (current == tradeSettings)
            return;
        tradeSettings = current;
        tradeSettingsRevision++;
    }

    private readonly record struct TradeSettings(int Roles, int Wait,
        (StockOrderSource Mode, float Min) Commercial, (StockOrderSource Mode, float Min) Office,
        (StockOrderSource Mode, float Min) Industry, (StockOrderSource Mode, float Min) Signature,
        (StockOrderSource Mode, float Min) Extractor, (StockOrderSource Mode, float Min) Cargo,
        (StockOrderSource Mode, float Min) Warehouse)
    {
        internal TradeSettings(UiOptions options) : this(options == null ? 0 :
                (options.Enabled ? 1 : 0) | (options.Commercial ? 2 : 0) | (options.Office ? 4 : 0) |
                (options.Industry ? 8 : 0) | (options.Signature ? 16 : 0) | (options.Extractor ? 32 : 0) |
                (options.Cargo ? 64 : 0) | (options.Warehouse ? 128 : 0) |
                (options.TestTradeGate ? 256 : 0) | (options.TestStockRefill ? 512 : 0),
            options?.PartnerWaitMinutes ?? 0,
            options == null ? default : (options.CommercialOrders, options.CommercialMinTonnes),
            options == null ? default : (options.OfficeOrders, options.OfficeMinTonnes),
            options == null ? default : (options.IndustryOrders, options.IndustryMinTonnes),
            options == null ? default : (options.SignatureOrders, options.SignatureMinTonnes),
            options == null ? default : (options.ExtractorOrders, options.ExtractorMinTonnes),
            options == null ? default : (options.CargoOrders, options.CargoMinTonnes),
            options == null ? default : (options.WarehouseOrders, options.WarehouseMinTonnes)) { }
    }

    internal static TradePolicyStamp CaptureTradePolicy(Entity property, Resource goods, bool buy)
    {
        var rule = CandidateRule(property, goods, buy);
        var terms = BookingBudget.Terms(VolumeRule(property, goods), StockMinimumOverride(property, goods));
        string role = StockRole(property);
        return new TradePolicyStamp(rule, buy ? terms.Target : terms.SellStart,
            buy ? terms.Maximum : terms.Reserve, terms.MinBatch, terms.MaxBatch, terms.IndependentFlow,
            PlanStock(property, goods, role).Mode, !buy || AllowsStockPurchase(property, goods),
            UiRegistration.Options?.AppliesTo(role) ?? true);
    }

    internal readonly struct TradePolicyStamp : IEquatable<TradePolicyStamp>
    {
        private readonly TradeRule rule;
        private readonly int waitMinutes, primaryLimit, secondaryLimit, minimumBatch, maximumBatch;
        private readonly bool independentFlow, stockAllowed, roleEnabled;
        private readonly StockOrderSource stockMode;

        internal TradePolicyStamp(TradeRule rule, int primaryLimit, int secondaryLimit, int minimumBatch,
            int maximumBatch, bool independentFlow, StockOrderSource stockMode, bool stockAllowed, bool roleEnabled)
        {
            this.rule = rule;
            waitMinutes = rule?.WaitMinutes ?? 0;
            this.primaryLimit = primaryLimit;
            this.secondaryLimit = secondaryLimit;
            this.minimumBatch = minimumBatch;
            this.maximumBatch = maximumBatch;
            this.independentFlow = independentFlow;
            this.stockMode = stockMode;
            this.stockAllowed = stockAllowed;
            this.roleEnabled = roleEnabled;
        }

        internal bool AllowsRemainder(bool ownedStock) => roleEnabled && rule?.RejectsAll != true && stockAllowed &&
            (!ownedStock || stockMode != StockOrderSource.Vanilla);

        public bool Equals(TradePolicyStamp other) => waitMinutes == other.waitMinutes &&
            primaryLimit == other.primaryLimit && secondaryLimit == other.secondaryLimit &&
            minimumBatch == other.minimumBatch && maximumBatch == other.maximumBatch &&
            independentFlow == other.independentFlow && stockMode == other.stockMode && stockAllowed == other.stockAllowed &&
            roleEnabled == other.roleEnabled &&
            TradeRule.Equivalent(rule, other.rule);

        public override bool Equals(object obj) => obj is TradePolicyStamp stamp && Equals(stamp);

        public override int GetHashCode() => HashCode.Combine(waitMinutes, primaryLimit, secondaryLimit,
            minimumBatch, maximumBatch, independentFlow, stockMode, stockAllowed && roleEnabled);
    }
}
