using System.Collections.Generic;
using Game.Economy;
using Unity.Entities;

namespace Cargo3.Briar;

// Recompiling the city can replace every TradeRule object. Comparing only the
// effective scopes seen by this request keeps unrelated edits local.
internal sealed class TradeCounterpartyPolicies(Resource goods, bool ownerBuys)
{
    private readonly Dictionary<Entity, BriarRuntime.TradePolicyStamp> policies = new();

    internal void Add(Entity property)
    {
        if (property != Entity.Null && !policies.ContainsKey(property))
            policies.Add(property, BriarRuntime.CaptureTradePolicy(property, goods, !ownerBuys));
    }

    internal bool IsCurrent()
    {
        foreach (var pair in policies)
            if (!pair.Value.Equals(BriarRuntime.CaptureTradePolicy(pair.Key, goods, !ownerBuys)))
                return false;
        return true;
    }
}
