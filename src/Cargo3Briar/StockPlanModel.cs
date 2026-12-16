using System;

namespace Cargo3.Briar;

public enum StockOrderSource
{
    Vanilla,
    Cargo3,
    SavedRules
}

internal sealed class StockOrderOverride
{
    public int? MinPercent { get; set; }
    public int? TargetPercent { get; set; }
    public int? MinOrderKg { get; set; }

    internal bool Empty => MinPercent == null && TargetPercent == null && MinOrderKg == null;
    internal bool Valid => MinPercent is not (< 0 or > 100) && TargetPercent is not (< 1 or > 100) &&
        MinOrderKg is not (< 0 or > 1_000_000) &&
        (!MinPercent.HasValue || !TargetPercent.HasValue || MinPercent <= TargetPercent);
}

internal readonly struct StockPlan
{
    internal readonly StockOrderSource Mode;
    internal readonly int MinimumPercent, TargetPercent, MinOrderKg;
    internal readonly StockOrderOverride Local;
    internal StockPlan(StockOrderSource mode, int minimum, int target, int minOrderKg, StockOrderOverride local)
    {
        Mode = mode;
        TargetPercent = local?.TargetPercent ?? target;
        MinimumPercent = Math.Min(local?.MinPercent ?? minimum, TargetPercent);
        MinOrderKg = local?.MinOrderKg ?? minOrderKg;
        Local = local;
    }

    internal static int Level(long capacity, int percent) =>
        (int)(Math.Clamp(capacity, 0, int.MaxValue) * percent / 100);

    internal int Purchase(long stock, long incoming, long outgoing, long room, int capacity, int maxBatch,
        ref bool refilling)
    {
        if (capacity <= 0 || stock < 0 || incoming < 0 || outgoing < 0 || maxBatch <= 0)
            return 0;
        int target = Level(capacity, TargetPercent);
        long projected = Math.Max(0, stock + incoming - outgoing);
        if (projected < Level(capacity, MinimumPercent))
            refilling = true;
        if (projected >= target)
            refilling = false;
        long amount = refilling ? Math.Min(Math.Min(Math.Max(0, room), target - projected), maxBatch) : 0;
        return amount >= Math.Max(1, MinOrderKg) ? (int)amount : 0;
    }
}
