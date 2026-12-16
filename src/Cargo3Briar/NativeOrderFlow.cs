using System;
using System.Collections.Generic;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Unity.Entities;

namespace Cargo3.Briar;

// The game still creates paths and bookings. SCC owns the logical order and
// carries its attempted partners and remaining quantity between native searches.
internal sealed class NativeOrderFlow
{
    private const uint CleanupGrace = 256;
    private const uint SearchLifetime = 4096;
    private const uint PreferredRetryInterval = 1024;
    private readonly EntityManager manager;
    private readonly Dictionary<(Entity Property, Resource Goods, bool Buying), Order> byOwner = new();
    private readonly Dictionary<Entity, Order> byCarrier = new();
    private readonly List<Order> pending = new();
    private readonly Queue<(Order Order, uint Frame)> expiry = new();

    private enum Phase { Searching, Checkout, Wait, Rest }

    private sealed class Order
    {
        internal Entity Carrier, Actor, Property, Partner;
        internal Resource Goods;
        internal SetupTargetType Kind;
        internal bool Buying, OwnedStock, CompanyPartial, Bound = true;
        internal int Remaining;
        internal (int Policy, int Options) PolicyVersion;
        internal bool PolicyChanged;
        internal BriarRuntime.TradePolicyStamp OwnerPolicy;
        internal TradeCounterpartyPolicies Candidates, AttemptedPolicies;
        internal uint Touched, FallbackAt, ProcessAt, CleanupAt;
        internal bool HasWait;
        internal Phase Phase;
        internal HashSet<Entity> Tried, Booked;
        internal ResourceBuyer Buy;
        internal ResourceExporter Sell;
        internal StorageTransfer Storage;
        internal int Signed => Kind == SetupTargetType.StorageTransfer && Buying ? -Remaining : Remaining;
    }

    internal NativeOrderFlow(EntityManager manager) => this.manager = manager;
    internal bool NeedsUpdate(uint frame) => pending.Count != 0 ||
        expiry.Count != 0 && Reached(frame, unchecked(expiry.Peek().Frame + SearchLifetime));
    internal bool HasOrders => byOwner.Count != 0;

    internal bool HasOwnerOrCarrier(Entity carrier, Entity property, Resource goods, bool buying) =>
        byCarrier.ContainsKey(carrier) || byOwner.ContainsKey((property, goods, buying));

    internal bool Blocks(Entity carrier, Entity property, Resource goods, bool buying)
    {
        if (!byOwner.TryGetValue((property, goods, buying), out var order) || order.Carrier == carrier)
            return false;
        if ((order.Phase is Phase.Checkout or Phase.Rest || PolicyIsCurrent(order)) &&
            (order.Phase != Phase.Searching || ReadNative(order, out int amount) && AmountMatches(order, amount)))
            return true;
        ReleaseHeldPath(order);
        return false;
    }

    internal bool WasTried(Entity carrier, Entity party) =>
        byCarrier.TryGetValue(carrier, out var order) && PolicyIsCurrent(order) &&
        (order.Tried?.Contains(party) == true || order.Booked?.Contains(party) == true);

    internal bool IsTracked(Entity carrier, Resource goods) =>
        byCarrier.TryGetValue(carrier, out var order) && order.Goods == goods &&
        (order.Phase == Phase.Checkout || PolicyIsCurrent(order)) &&
        BriarRuntime.Property(order.Actor) == order.Property;

    internal bool UsesCompanyPartial(Entity carrier, Resource goods) => IsTracked(carrier, goods) &&
        byCarrier[carrier].CompanyPartial;

    internal bool BlocksSetup(Entity carrier, Entity property, Resource goods, bool buying, SetupTargetType kind,
        int signedAmount)
    {
        if (Blocks(carrier, property, goods, buying))
            return true;
        if (!byCarrier.TryGetValue(carrier, out var order) ||
            order.Property != property || order.Goods != goods || order.Buying != buying)
            return false;
        if (order.Phase is Phase.Checkout or Phase.Rest)
            return true;
        if (!PolicyIsCurrent(order))
        {
            ReleaseHeldPath(order);
            return false;
        }
        if (order.Phase != Phase.Searching)
            return true;
        if (!ReadNative(order, out int live) || !AmountMatches(order, live))
        {
            // The game replaced the native request. RankedTradePaths handles
            // its isolated old result writer; the stale trade lock must go.
            Release(order);
            return false;
        }
        return order.Kind != kind || order.Signed != signedAmount;
    }

    internal bool BlocksCheckout(Entity carrier, Entity property, Resource goods, bool buying) =>
        Blocks(carrier, property, goods, buying) ||
        byOwner.TryGetValue((property, goods, buying), out var order) && order.Carrier == carrier &&
        (order.Phase is Phase.Checkout or Phase.Rest || PolicyIsCurrent(order)) && order.Phase != Phase.Searching;

    internal bool OwnsStock(Entity carrier, Resource goods, int signedAmount) =>
        byCarrier.TryGetValue(carrier, out var order) && PolicyIsCurrent(order) &&
        order.Goods == goods && order.Signed == signedAmount && order.OwnedStock;

    internal bool TryGetOrderDeadline(Entity carrier, Resource goods, out uint deadline)
    {
        if (byCarrier.TryGetValue(carrier, out var order) && PolicyIsCurrent(order) &&
            order.Goods == goods && order.HasWait)
        {
            deadline = order.FallbackAt;
            return true;
        }
        deadline = 0;
        return false;
    }

    internal bool KeepsWait(Entity property, Resource goods, bool buying) =>
        byOwner.ContainsKey((property, goods, buying));

    internal void Track(Entity carrier, Entity actor, Entity property, Resource goods, bool buying, SetupTargetType kind,
        int signedAmount, int revision, uint frame, uint? fallbackAt, bool ownedStock, bool companyPartial = false,
        TradeCounterpartyPolicies candidates = null)
    {
        if (signedAmount == 0 || signedAmount == int.MinValue || Blocks(carrier, property, goods, buying))
            return;
        if (byCarrier.TryGetValue(carrier, out var previous))
        {
            if (previous.Actor == actor && previous.Property == property && previous.Goods == goods &&
                previous.Kind == kind && previous.Signed == signedAmount && PolicyIsCurrent(previous))
            {
                previous.Candidates = candidates ?? previous.Candidates;
                previous.CompanyPartial |= companyPartial;
                if (!previous.HasWait && fallbackAt.HasValue)
                {
                    previous.HasWait = true;
                    previous.FallbackAt = fallbackAt.Value;
                }
                Touch(previous, frame);
                return;
            }
            Release(previous);
        }

        var order = new Order
        {
            Carrier = carrier, Actor = actor, Property = property, Goods = goods, Buying = buying, Kind = kind,
            Remaining = Math.Abs(signedAmount),
            PolicyVersion = (revision, BriarRuntime.TradePolicyVersion.Options),
            OwnerPolicy = BriarRuntime.CaptureTradePolicy(property, goods, buying), Candidates = candidates,
            HasWait = fallbackAt.HasValue, FallbackAt = fallbackAt.GetValueOrDefault(), OwnedStock = ownedStock,
            CompanyPartial = companyPartial
        };
        if (!ReadNative(order, out int amount, capture: true) || amount != signedAmount)
            return;
        byOwner.Add((property, goods, buying), order);
        byCarrier.Add(carrier, order);
        Touch(order, frame);
    }

    internal bool ContinueRejected(Entity carrier, Resource goods, Entity partner, uint frame)
    {
        if (!IsTracked(carrier, goods) || !byCarrier.TryGetValue(carrier, out var order) ||
            order.Phase != Phase.Searching || partner == Entity.Null || !ReadNative(order, out int amount) ||
            !AmountMatches(order, amount) ||
            !ClearNativePath(carrier))
            return false;

        Remember(order, partner);
        // Storage discovery may have put a smaller candidate-specific cap on the
        // native request. Restore the entire unbooked amount for a different party.
        SetNativeAmount(order);
        Touch(order, frame);
        return true;
    }

    internal bool ObserveNoPartner(Entity carrier, Resource goods, uint frame)
    {
        if (!IsTracked(carrier, goods) || !byCarrier.TryGetValue(carrier, out var order) ||
            order.Phase != Phase.Searching || !ReadNative(order, out int amount) || !AmountMatches(order, amount))
            return false;

        if (!order.HasWait || Reached(frame, order.FallbackAt) || !PassiveCompanions(carrier))
        {
            Release(order);
            return false;
        }
        // The first attempt's original deadline is kept even when every selected
        // partner is already exhausted. Leave a native Pending order in place.
        manager.SetComponentData(carrier, new PathInformation { m_State = PathFlags.Pending });
        if (manager.HasBuffer<PathElement>(carrier))
            manager.GetBuffer<PathElement>(carrier).Clear();
        if (manager.HasComponent<PathOwner>(carrier))
        {
            var owner = manager.GetComponentData<PathOwner>(carrier);
            owner.m_State = PathFlags.Pending;
            manager.SetComponentData(carrier, owner);
        }
        if (manager.HasBuffer<PathInformations>(carrier))
            manager.GetBuffer<PathInformations>(carrier).Clear();
        order.Phase = Phase.Wait;
        uint retry = unchecked(frame + PreferredRetryInterval);
        order.ProcessAt = Reached(retry, order.FallbackAt) ? order.FallbackAt : retry;
        pending.Add(order);
        return true;
    }

    internal void Watch(Entity carrier, Resource goods, Entity partner, uint frame)
    {
        if (!IsTracked(carrier, goods) || !byCarrier.TryGetValue(carrier, out var order) ||
            order.Phase != Phase.Searching || partner == Entity.Null)
            return;
        order.Partner = partner;
        order.CleanupAt = unchecked(frame + CleanupGrace);
        order.Phase = Phase.Checkout;
        pending.Add(order);
    }

    internal void Confirm(Entity carrier, Entity seller, Entity buyer, Resource goods, int booked, uint frame)
    {
        if (byCarrier.TryGetValue(carrier, out var order) &&
            order.Actor == (order.Buying ? buyer : seller))
            Confirm(carrier, goods, order.Buying ? seller : buyer, booked, frame);
    }

    // Returns whether this purchase/sale is still the same logical order after
    // confirming the actual newly booked quantity.
    internal bool Confirm(Entity carrier, Resource goods, Entity partner, int booked, uint frame)
    {
        if (!byCarrier.TryGetValue(carrier, out var order) || order.Goods != goods ||
            order.Phase != Phase.Checkout || order.Partner != partner || booked <= 0 || booked > order.Remaining ||
            BriarRuntime.Property(order.Actor) != order.Property)
            return false;
        order.Remaining -= booked;
        if (order.Remaining == 0)
        {
            Release(order);
            return false;
        }
        order.Booked ??= new HashSet<Entity>();
        order.Booked.Add(partner);
        order.Phase = Phase.Rest;
        order.ProcessAt = unchecked(frame + 1);
        return true;
    }

    internal void Tick(uint frame, int revision, bool enabled)
    {
        if (!enabled)
        {
            Clear();
            return;
        }

        for (int i = pending.Count - 1; i >= 0; i--)
        {
            var order = pending[i];
            if (!order.Bound || order.Phase == Phase.Searching)
            {
                pending.RemoveAt(i);
                continue;
            }
            bool currentPolicy = PolicyIsCurrent(order, revision);
            if (currentPolicy && (order.Phase is Phase.Wait or Phase.Rest) &&
                !Reached(frame, order.ProcessAt))
                continue;
            if (!manager.Exists(order.Carrier) ||
                BriarRuntime.Property(order.Actor) != order.Property)
                ReleaseHeldPath(order);
            else if (order.Phase == Phase.Wait)
            {
                if (!currentPolicy)
                    ReleaseHeldPath(order);
                else if (!ReadNative(order, out int amount) || !AmountMatches(order, amount) ||
                    !IsHoldingPath(order.Carrier) || !ClearNativePath(order.Carrier))
                    Release(order);
                else
                {
                    if (!Reached(frame, order.FallbackAt))
                    {
                        order.Tried?.Clear();
                        order.AttemptedPolicies = null;
                    }
                    Resume(order, frame);
                }
            }
            else if (order.Phase == Phase.Checkout)
            {
                ObserveCheckoutCleanup(order, frame, currentPolicy);
            }
            else
            {
                if (currentPolicy || AdoptPolicyForRemainder(order, revision))
                {
                    if (Reached(frame, order.ProcessAt))
                        TrySubmitRest(order, frame);
                }
                else
                    Release(order);
            }
            if (!order.Bound || order.Phase == Phase.Searching)
                pending.RemoveAt(i);
        }

        while (expiry.Count != 0 && Reached(frame, unchecked(expiry.Peek().Frame + SearchLifetime)))
        {
            var entry = expiry.Dequeue();
            if (entry.Order.Bound && entry.Order.Phase == Phase.Searching && entry.Order.Touched == entry.Frame)
            {
                var order = entry.Order;
                if (PolicyIsCurrent(order, revision) && BriarRuntime.Property(order.Actor) == order.Property &&
                    ReadNative(order, out int amount) && AmountMatches(order, amount))
                    Touch(order, frame);
                else
                    Release(order);
            }
        }
    }

    private void ObserveCheckoutCleanup(Order order, uint frame, bool currentPolicy)
    {
        if (!ReadNative(order, out int amount) || !AmountMatches(order, amount, authorized: true))
        {
            // A removed request may represent a non-observable transaction. It
            // cannot safely be duplicated without a positive booking receipt.
            Release(order);
            return;
        }
        if (!manager.HasComponent<PathInformation>(order.Carrier) && !HasCompanions(order.Carrier))
        {
            // The verified native consumer dropped only the route and kept the
            // economic request. Its own next setup can continue the same order.
            Remember(order, order.Partner);
            SetNativeAmount(order);
            if (currentPolicy)
                Resume(order, frame);
            else
                Release(order);
            return;
        }
        if (Reached(frame, order.CleanupAt))
            Release(order);
    }

    private void TrySubmitRest(Order order, uint frame)
    {
        var carrier = order.Carrier;
        if (manager.HasComponent<Deleted>(carrier) || manager.HasComponent<Destroyed>(carrier))
        {
            Release(order);
            return;
        }
        if (!manager.HasComponent<PathInformation>(carrier) && !manager.HasBuffer<PathElement>(carrier) &&
            !HasCompanions(carrier) && !manager.HasComponent<ResourceBuyer>(carrier) &&
            !manager.HasComponent<ResourceExporter>(carrier) && !manager.HasComponent<StorageTransfer>(carrier))
        {
            if (WaitForCompanyDispatch(order))
            {
                // Native checkout replaces CurrentTrading and refuses a second
                // exporting trip. Keep the residual order until the first part
                // has left the dispatch queue instead of overwriting it.
                order.ProcessAt = unchecked(frame + 16);
                return;
            }
            switch (order.Kind)
            {
                case SetupTargetType.ResourceSeller:
                    order.Buy.m_AmountNeeded = order.Signed;
                    manager.AddComponentData(carrier, order.Buy);
                    break;
                case SetupTargetType.ResourceExport:
                    order.Sell.m_Amount = order.Signed;
                    manager.AddComponentData(carrier, order.Sell);
                    break;
                default:
                    order.Storage.m_Amount = order.Signed;
                    manager.AddComponentData(carrier, order.Storage);
                    break;
            }
            Resume(order, frame);
            return;
        }
        order.ProcessAt = unchecked(frame + 16);
    }

    private bool WaitForCompanyDispatch(Order order)
    {
        var carrier = order.Carrier;
        if (order.Kind == SetupTargetType.StorageTransfer)
            return false;
        if (manager.HasBuffer<CurrentTrading>(carrier) && manager.GetBuffer<CurrentTrading>(carrier, true).Length != 0)
            return true;
        if (order.Kind == SetupTargetType.ResourceExport && manager.HasBuffer<TripNeeded>(carrier))
        {
            foreach (var trip in manager.GetBuffer<TripNeeded>(carrier, true))
                if (trip.m_Purpose == Purpose.Exporting)
                    return true;
        }
        return false;
    }

    private void SetNativeAmount(Order order)
    {
        switch (order.Kind)
        {
            case SetupTargetType.ResourceSeller:
                var buy = manager.GetComponentData<ResourceBuyer>(order.Carrier);
                buy.m_AmountNeeded = order.Signed;
                manager.SetComponentData(order.Carrier, buy);
                break;
            case SetupTargetType.ResourceExport:
                var sell = manager.GetComponentData<ResourceExporter>(order.Carrier);
                sell.m_Amount = order.Signed;
                manager.SetComponentData(order.Carrier, sell);
                break;
            default:
                var storage = manager.GetComponentData<StorageTransfer>(order.Carrier);
                storage.m_Amount = order.Signed;
                manager.SetComponentData(order.Carrier, storage);
                break;
        }
    }

    private bool ReadNative(Order order, out int amount, bool capture = false)
    {
        var carrier = order.Carrier;
        amount = 0;
        if (!manager.Exists(carrier) || manager.HasComponent<Deleted>(carrier) || manager.HasComponent<Destroyed>(carrier))
            return false;
        switch (order.Kind)
        {
            case SetupTargetType.ResourceSeller when manager.HasComponent<ResourceBuyer>(carrier):
                var buy = manager.GetComponentData<ResourceBuyer>(carrier);
                if ((buy.m_Payer == Entity.Null ? carrier : buy.m_Payer) != order.Actor)
                    return false;
                if (capture)
                    order.Buy = buy;
                amount = buy.m_AmountNeeded;
                return buy.m_ResourceNeeded == order.Goods;
            case SetupTargetType.ResourceExport when manager.HasComponent<ResourceExporter>(carrier):
                var sell = manager.GetComponentData<ResourceExporter>(carrier);
                if (capture)
                    order.Sell = sell;
                amount = sell.m_Amount;
                return sell.m_Resource == order.Goods;
            case SetupTargetType.StorageTransfer when manager.HasComponent<StorageTransfer>(carrier):
                var storage = manager.GetComponentData<StorageTransfer>(carrier);
                if (capture)
                    order.Storage = storage;
                amount = storage.m_Amount;
                return storage.m_Resource == order.Goods && (amount < 0) == order.Buying;
            default:
                return false;
        }
    }

    private bool ClearNativePath(Entity carrier)
    {
        // Keep paths with another result writer out of the in-place retry.
        if (!PassiveCompanions(carrier))
            return false;
        if (manager.HasBuffer<PathElement>(carrier))
            manager.RemoveComponent<PathElement>(carrier);
        if (manager.HasComponent<PathInformation>(carrier))
            manager.RemoveComponent<PathInformation>(carrier);
        if (manager.HasComponent<PathOwner>(carrier))
            manager.RemoveComponent<PathOwner>(carrier);
        if (manager.HasBuffer<PathInformations>(carrier))
            manager.RemoveComponent<PathInformations>(carrier);
        return true;
    }

    private bool PassiveCompanions(Entity carrier)
    {
        if (!HasCompanions(carrier))
            return true;
        if (!manager.HasComponent<PathInformation>(carrier))
            return false;
        if (manager.HasComponent<PathOwner>(carrier))
        {
            var owner = manager.GetComponentData<PathOwner>(carrier);
            if (owner.m_ElementIndex != 0 || (owner.m_State & ~(PathFlags.Pending | PathFlags.Updated | PathFlags.Failed)) != 0)
                return false;
        }
        if (!manager.HasBuffer<PathInformations>(carrier))
            return true;
        var rows = manager.GetBuffer<PathInformations>(carrier, true);
        if (rows.Length == 0)
            return true;
        if (rows.Length != 1)
            return false;
        var path = manager.GetComponentData<PathInformation>(carrier);
        var row = rows[0];
        return row.m_Origin == path.m_Origin && row.m_Destination == path.m_Destination &&
            row.m_Distance == path.m_Distance && row.m_Duration == path.m_Duration &&
            row.m_TotalCost == path.m_TotalCost && row.m_Methods == path.m_Methods &&
            (row.m_State & ~(PathFlags.Pending | PathFlags.Updated | PathFlags.Failed)) == 0;
    }

    private static bool AmountMatches(Order order, int amount, bool authorized = false) =>
        amount == order.Signed ||
        (authorized || order.OwnedStock) && amount != 0 && (amount < 0) == (order.Signed < 0) &&
        Math.Abs((long)amount) < order.Remaining;

    private bool HasCompanions(Entity carrier) =>
        manager.HasComponent<PathOwner>(carrier) || manager.HasBuffer<PathInformations>(carrier);

    private bool IsHoldingPath(Entity carrier) =>
        manager.Exists(carrier) && manager.HasComponent<PathInformation>(carrier) &&
        manager.GetComponentData<PathInformation>(carrier) is
            { m_State: PathFlags.Pending, m_Origin: var origin, m_Destination: var destination } &&
        origin == Entity.Null && destination == Entity.Null;

    private void Remember(Order order, Entity partner)
    {
        order.Tried ??= new HashSet<Entity>();
        if (!order.Tried.Add(partner))
            return;
        order.AttemptedPolicies ??= new TradeCounterpartyPolicies(order.Goods, order.Buying);
        order.AttemptedPolicies.Add(BriarRuntime.Property(partner));
    }

    private static bool PolicyIsCurrent(Order order) => PolicyIsCurrent(order, BriarRuntime.PolicyRevision);

    private static bool PolicyIsCurrent(Order order, int revision)
    {
        var version = (revision, BriarRuntime.TradePolicyVersion.Options);
        if (order.PolicyVersion == version)
            return !order.PolicyChanged;
        order.PolicyChanged = !order.OwnerPolicy.Equals(BriarRuntime.CaptureTradePolicy(order.Property, order.Goods, order.Buying)) ||
            order.Candidates?.IsCurrent() == false || order.AttemptedPolicies?.IsCurrent() == false;
        order.PolicyVersion = version;
        return !order.PolicyChanged;
    }

    private static bool AdoptPolicyForRemainder(Order order, int revision)
    {
        var policy = BriarRuntime.CaptureTradePolicy(order.Property, order.Goods, order.Buying);
        if (!policy.AllowsRemainder(order.OwnedStock))
            return false;
        // The committed portion keeps its booking and exclusions. Only the
        // unbooked balance can search under the changed constraints.
        if (!order.OwnerPolicy.Equals(policy))
            order.HasWait = false;
        order.Tried?.Clear();
        order.AttemptedPolicies = null;
        order.Candidates = null;
        order.OwnerPolicy = policy;
        order.PolicyVersion = (revision, BriarRuntime.TradePolicyVersion.Options);
        order.PolicyChanged = false;
        return true;
    }

    private void Touch(Order order, uint frame)
    {
        if (order.Touched == frame && order.Touched != 0)
            return;
        order.Touched = frame;
        expiry.Enqueue((order, frame));
    }

    private void Resume(Order order, uint frame)
    {
        order.Phase = Phase.Searching;
        Touch(order, frame);
    }

    private void Release(Order order)
    {
        if (!order.Bound)
            return;
        order.Bound = false;
        byOwner.Remove((order.Property, order.Goods, order.Buying));
        byCarrier.Remove(order.Carrier);
    }

    internal void AbortRejected(Entity carrier, Resource goods)
    {
        if (byCarrier.TryGetValue(carrier, out var order) && order.Goods == goods && order.Phase == Phase.Searching)
            Release(order);
    }

    private void ReleaseHeldPath(Order order)
    {
        if (order.Phase == Phase.Wait && IsHoldingPath(order.Carrier))
            ClearNativePath(order.Carrier);
        Release(order);
    }

    internal void Clear()
    {
        foreach (var order in pending)
            ReleaseHeldPath(order);
        pending.Clear();
        byOwner.Clear();
        byCarrier.Clear();
        expiry.Clear();
    }

    private static bool Reached(uint frame, uint boundary) => unchecked((int)(frame - boundary)) >= 0;
}
