using System;
using System.Collections.Generic;
using Game.Economy;
using Unity.Entities;

namespace Cargo3.Briar;

internal static partial class BriarRuntime
{
    internal static readonly Resource[] StorageGoods =
    {
        Resource.Textiles, Resource.Pharmaceuticals, Resource.ConvenienceFood, Resource.Beverages,
        Resource.Furniture, Resource.Electronics, Resource.Petrochemicals, Resource.Paper, Resource.Food,
        Resource.Plastics, Resource.Vehicles, Resource.Chemicals, Resource.Minerals, Resource.Grain,
        Resource.Timber, Resource.Metals, Resource.Wood, Resource.Stone, Resource.Oil, Resource.Meals,
        Resource.Vegetables, Resource.Ore, Resource.Fish, Resource.Cotton, Resource.Livestock,
        Resource.Coal, Resource.Concrete, Resource.Machinery, Resource.Steel
    };
    private static readonly Dictionary<(Entity, Resource), PolicyRule> ScheduledStorage = new();
    private static int scheduledPolicyRevision = -1;
    internal static StockOrderRule BaseStockOrders => profile?.BaseStock;

    // Enumerated only on a policy revision. Tenants are read from the property
    // when its scheduled order check runs so Change Company may replace them.
    internal static IEnumerable<(Entity Property, Resource Goods, string Role, StockOrderRule Rule, bool Buy, bool Sell)>
        StorageOrderPolicies()
    {
        RefreshScheduledStorage();
        foreach (var entry in ScheduledStorage)
        {
            var (owner, goods) = entry.Key;
            var buy = DiagnosticStages.TradeGateEnabled ? EffectiveBuilding(owner, goods, true) : null;
            var sell = DiagnosticStages.TradeGateEnabled ? EffectiveBuilding(owner, goods, false) : null;
            yield return (owner, goods, Roles[owner], entry.Value.NativeStock,
                buy?.BuyMode != 4 && !BuildingProducerInputDisabled(owner, goods, buy), sell?.SellMode != 4);
        }
    }

    private static PolicyRule ScheduledStorageVolume(Entity owner, Resource goods)
    {
        RefreshScheduledStorage();
        return ScheduledStorage.GetValueOrDefault((owner, goods));
    }

    private static void RefreshScheduledStorage()
    {
        if (scheduledPolicyRevision == PolicyRevision)
            return;
        ScheduledStorage.Clear();
        var baseStock = BaseStockOrders is { Valid: true } levels ? new PolicyRule { NativeStock = levels } : null;
        foreach (var ownerRole in Roles)
        {
            var (owner, role) = ownerRole;
            if (role is not ("Cargo" or "Warehouse"))
                continue;
            EvaluatedRules.TryGetValue((owner, Resource.NoResource), out var fallback);
            var parentStock = ResolveScheduledStock(fallback);
            foreach (var goods in StorageGoods)
            {
                EvaluatedRules.TryGetValue((owner, goods), out var exact);
                if (exact is { NativeRefillEligible: false, NativeStock: null })
                    continue;
                var inherited = fallback?.RootGoods is { Length: > 0 } scope && Array.IndexOf(scope, goods.ToString()) < 0
                    ? null : parentStock;
                var chosen = ResolveScheduledStock(exact) ?? inherited ?? baseStock;
                if (chosen?.NativeStock is { Valid: true })
                    ScheduledStorage.Add((owner, goods), chosen);
            }
        }
        scheduledPolicyRevision = PolicyRevision;
    }

    private static PolicyRule ResolveScheduledStock(PolicyRule policy)
    {
        if (policy?.NativeStock != null)
            return policy;
        if (policy == null || !policy.StockConfigured || policy.NativeRefillEligible == false)
            return null;
        return new PolicyRule
        {
            NativeStock = new StockOrderRule
            {
                Minimum = policy.Minimum, Target = policy.Target,
                Maximum = policy.Maximum > 0 ? policy.Maximum : int.MaxValue,
                SellStart = policy.SellStart, Reserve = policy.Reserve,
                MinBatch = Math.Max(1, policy.MinBatch),
                MaxBatch = policy.MaxBatch > 0 ? policy.MaxBatch : int.MaxValue,
                IndependentFlow = policy.IndependentFlow, BalancedFlow = policy.BalancedFlow
            }
        };
    }
}
