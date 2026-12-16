using System;
using Game.Economy;

namespace Cargo3.Briar;

internal static class ProducerOrderRules
{
    internal static int InputTarget(int capacity, int inputs, int shares, int percent, int weight, long allWeights)
    {
        if (capacity <= 0 || inputs <= 0 || shares < inputs || percent is < 1 or > 100 ||
            weight <= 0 || allWeights < weight)
            return 0;
        return (int)Math.Min(int.MaxValue,
            (decimal)capacity * inputs * percent * weight / (shares * 100m * allWeights));
    }

    internal static int OutputTarget(int tonnes, bool fullTruck, int truckMaximum) =>
        truckMaximum > 0 && tonnes is >= 4 and <= 1000
            ? Math.Min(truckMaximum, fullTruck ? truckMaximum : tonnes * 1000) : 0;

    internal static int ProductionReserve(int capacity, int outputTarget, int inputs, int minimumBatch,
        long inputWeight, int outputWeight)
    {
        if (outputWeight <= 0 || inputWeight < 0)
            return 0;
        long growth = Math.Max(0, outputWeight - inputWeight);
        long growthReserve = (outputTarget * growth + outputWeight - 1) / outputWeight;
        return (int)Math.Min(growthReserve, Math.Max(0, capacity - inputs * (long)Math.Max(1, minimumBatch)));
    }

    internal static int InputRoom(long physicalRoom, int capacity, long used, long allIncoming, int outputStock,
        int reserve, long stockAndIncoming, int resourceMaximum, int minimumBatch, bool belowStart)
    {
        long remaining = Math.Max(0, resourceMaximum - stockAndIncoming);
        long room = Math.Max(0, capacity - used - allIncoming - Math.Max(0, reserve - outputStock));
        if (room < minimumBatch && belowStart)
            room = physicalRoom;
        return (int)Math.Max(0, Math.Min(physicalRoom, Math.Min(remaining, room)));
    }

    internal static uint ShipmentWaitFrames(int minutes) =>
        (uint)Math.Max(1, ((long)minutes * 262144 + 1439) / 1440);

    internal static int OutputAmount(long stock, int target, bool allowSmall, int truckMaximum) =>
        stock > 0 && target > 0 && (stock >= target || allowSmall) ? (int)Math.Min(stock, truckMaximum) : 0;

    internal static uint InputRetryDelay(int attempts) =>
        (uint)(256 << Math.Min(4, Math.Max(0, attempts - 1)));
}

internal static partial class BriarRuntime
{
    internal static bool ProducerInputPolicy(Unity.Entities.Entity owner, Resource goods, out int? minimum,
        out int? target, out int maximum, out int minimumBatch, out int maximumBatch)
    {
        minimum = ProducerInputValue(owner, goods, 9, x => x.Minimum);
        target = ProducerInputValue(owner, goods, 5, x => x.Target);
        maximum = ProducerInputValue(owner, goods, 10, x => x.Maximum) ?? int.MaxValue;
        minimumBatch = Math.Max(1, ProducerInputValue(owner, goods, 7, x => x.MinBatch) ?? profile?.BaseStock?.MinBatch ?? 1);
        maximumBatch = ProducerInputValue(owner, goods, 8, x => x.MaxBatch) ?? profile?.BaseStock?.MaxBatch ?? int.MaxValue;
        return AllowsRulePurchase(owner, goods);
    }

    private static int? ProducerInputValue(Unity.Entities.Entity owner, Resource goods, int bit, Func<PolicyRule, int> get)
    {
        int flag = 1 << bit;
        if (EvaluatedRules.TryGetValue((owner, goods), out var exact) &&
            exact.StockConfigured && (exact.LocalStockFields == null || (exact.LocalStockFields.Value & flag) != 0))
            return get(exact);
        if (!EvaluatedRules.TryGetValue((owner, Resource.NoResource), out var parent) ||
            !parent.StockConfigured || parent.RootStockFields.HasValue && (parent.RootStockFields.Value & flag) == 0 ||
            parent.RootGoods.Length != 0 && Array.IndexOf(parent.RootGoods, goods.ToString()) == -1)
            return null;
        return get(parent);
    }
}
