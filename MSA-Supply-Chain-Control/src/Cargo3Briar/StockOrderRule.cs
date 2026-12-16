using System;

namespace Cargo3.Briar;

internal sealed class StockOrderRule
{
    public int Minimum { get; set; }
    public int Target { get; set; }
    public int Maximum { get; set; }
    public int SellStart { get; set; }
    public int Reserve { get; set; }
    public int MinBatch { get; set; }
    public int MaxBatch { get; set; }
    public bool IndependentFlow { get; set; }
    public bool BalancedFlow { get; set; }
    public bool Refilling { get; set; }

    internal bool Valid =>
        Minimum >= 0 && Target >= 0 && Maximum >= Target && Reserve >= 0 && Maximum >= Reserve &&
        SellStart >= 0 && Maximum >= SellStart && (IndependentFlow && !BalancedFlow || Minimum <= Target) &&
        MinBatch > 0 && MaxBatch >= MinBatch;

    internal static StockOrderRule WithBatchLimits(StockOrderRule saved, int? minimumBatchOverride, int maximumOrder)
    {
        int minimumBatch = Math.Max(1, minimumBatchOverride ?? saved.MinBatch);
        int maximumBatch = Math.Min(saved.MaxBatch, maximumOrder);
        return minimumBatch == saved.MinBatch && maximumBatch == saved.MaxBatch ? saved : new StockOrderRule
        {
            Minimum = saved.Minimum, Target = saved.Target, Maximum = saved.Maximum, SellStart = saved.SellStart,
            Reserve = saved.Reserve, MinBatch = minimumBatch, MaxBatch = maximumBatch,
            IndependentFlow = saved.IndependentFlow, BalancedFlow = saved.BalancedFlow, Refilling = saved.Refilling
        };
    }

    // Cargo2 5.1.2 ChainRules.OrderAmount. Local BalancedFlow is an independent-flow
    // setting. The separate, globally disabled CargoBalanceRules is not used here.
    internal int Amount(long stock, long incoming, long outgoing, long room, int direction,
        bool canBuy, bool canSell, bool preferSell, ref bool refilling)
    {
        if (stock < 0 || incoming < 0 || outgoing < 0 || room < 0)
            return 0;
        long projected = stock + incoming - outgoing;
        long available = Math.Max(0, stock - outgoing);
        if (!IndependentFlow || BalancedFlow)
        {
            if (projected < Minimum)
                refilling = true;
            if (projected >= Target)
                refilling = false;
        }
        else
        {
            refilling = false;
        }

        long buy = canBuy && (!IndependentFlow || !BalancedFlow || refilling)
            ? Math.Min(MaxBatch, Math.Min(room, Math.Max(0, Target - projected)))
            : 0;
        long sell = canSell ? Sale(available, projected, refilling) : 0;

        if (buy < MinBatch || !IndependentFlow && !refilling)
            buy = 0;
        if (sell < MinBatch)
            sell = 0;
        if (IndependentFlow)
        {
            if (direction < 0)
                return -(int)buy;
            if (direction > 0 || preferSell && sell > 0)
                return (int)sell;
        }
        return buy > 0 ? -(int)buy : (int)sell;
    }

    private long Sale(long available, long projected, bool refilling)
    {
        long excess = Math.Max(0, available - Reserve);
        if (IndependentFlow)
            return available >= SellStart ? Math.Min(MaxBatch, excess) : 0;
        return !refilling && projected > Maximum ? Math.Min(MaxBatch, Math.Min(excess, projected - Target)) : 0;
    }
}
