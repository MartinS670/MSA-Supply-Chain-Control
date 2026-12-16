using Game.Economy;
using Game.Pathfind;
using Unity.Entities;

namespace Cargo3.Briar;

internal static partial class BriarRuntime
{
    private static int stockOverrideRevision = -1;
    private static bool hasStockOverrides;

    internal static bool ShouldCheckStockSetup => DiagnosticStages.StockRefillEnabled &&
        UiRegistration.Options?.StockOrdersConfigured == true;

    internal static bool MinimumOrderEnabled => !SteeringPaused && UiRegistration.Options is { Enabled: true } options &&
        (options.StockMinimumConfigured || HasStockOverrides());

    internal static bool UsesNewStockPlanning => UiRegistration.Options is { } options &&
        (options.StockOrdersConfigured || options.StockMinimumConfigured || HasStockOverrides());

    private static bool HasStockOverrides()
    {
        if (stockOverrideRevision != PolicyRevision)
        {
            hasStockOverrides = false;
            foreach (var pair in EvaluatedRules)
                if (ManagesTradeResource(pair.Key.Item2) && pair.Value.StockOverride is { Empty: false } saved && (saved.MinOrderKg.HasValue ||
                    StockRole(pair.Key.Item1) is not ("Cargo" or "Warehouse")))
                {
                    hasStockOverrides = true;
                    break;
                }
            stockOverrideRevision = PolicyRevision;
        }
        return hasStockOverrides;
    }

    private static string StockRole(Entity property) => Roles.TryGetValue(property, out string role)
        ? role : UiRegistration.UiRoleFor(em, property);

    internal static StockPlan PlanStock(Entity property, Resource goods, string role)
    {
        var options = UiRegistration.Options;
        if (!ManagesTradeResource(goods) || options == null || !options.AppliesTo(role))
            return new StockPlan(StockOrderSource.Vanilla, 60, 90, 0, null);

        var (mode, min, target, minimumKg) = options.StockFor(role);
        EvaluatedRules.TryGetValue((property, goods), out var exact);
        return new StockPlan(mode, min, target, minimumKg, exact?.StockOverride);
    }

    internal static StockPlan PlanStock(Entity property, Resource goods) => PlanStock(property, goods, StockRole(property));

    internal static int StockMinimumOrder(Entity property, Resource goods) =>
        StockMinimumOverride(property, goods) ?? 0;

    internal static int? StockMinimumOverride(Entity property, Resource goods)
    {
        if (!MinimumOrderEnabled)
            return null;
        var plan = PlanStock(property, goods);
        return plan.Local?.MinOrderKg ?? (plan.MinOrderKg > 0 ? plan.MinOrderKg : null);
    }

    internal static bool ManagedVanillaBuy(Entity owner, SetupTargetType kind, Resource goods,
        int amount, World world, uint frame)
    {
        if (!ShouldCheckStockSetup || !IsReady || kind != SetupTargetType.ResourceSeller ||
            owner == Entity.Null || !em.Exists(owner) ||
            !NativeBookingAcceptance.For(world).IsPhysical(goods))
            return false;
        var property = Property(owner);
        var role = StockRole(property);
        if (PlanStock(property, goods, role).Mode != StockOrderSource.Cargo3)
            return false;

        return role is ("Commercial" or "Office" or "Industry" or "Signature" or "Extractor") &&
            world.GetExistingSystemManaged<NativeProducerInputs>()?
                .ControlsForeignBuy(owner, property, goods, amount, frame) == true;
    }

    internal static bool AllowsStockPurchase(Entity property, Resource goods)
    {
        if (!ManagesTradeResource(goods) || !DiagnosticStages.TradeGateEnabled)
            return true;
        return AllowsRulePurchase(property, goods);
    }

    private static bool AllowsRulePurchase(Entity property, Resource goods)
    {
        var building = EffectiveBuilding(property, goods, true);
        if (BuildingProducerInputDisabled(property, goods, building))
            return false;
        return (AppliedDistrictPolicy(property, goods, true) ?? building)?.BuyMode != 4;
    }

    private static bool BuildingProducerInputDisabled(Entity property, Resource goods, PolicyRule rule) =>
        rule?.ProducerInputDisabled == true || rule is { InheritStock: true, ProducerInputDisabled: null } &&
        goods != Resource.NoResource && EvaluatedRules.TryGetValue((property, Resource.NoResource), out var fallback) &&
        fallback is { BuyConfigured: true, ProducerInputDisabled: true };
}
