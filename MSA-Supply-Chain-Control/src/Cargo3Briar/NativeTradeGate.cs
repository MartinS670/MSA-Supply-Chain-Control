using System;
using System.Collections.Generic;
using System.Reflection;
using Purpose = Colossal.Serialization.Entities.Purpose;
using Game;
using Game.Citizens;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace Cargo3.Briar;

// The optional measurement add-on can subscribe without making the pilot depend on it.
public static class NativeTradeTrace
{
    public static Action<uint, Entity, Entity, Resource, int, string> Candidate { get; set; }
    public static Action<uint, Entity, Resource, int> Refill { get; set; }
    public static Action<uint, Entity, Resource, int> StockOrder { get; set; }
    public static Action<uint, Entity, Resource, int, long, long, long, long, int, int, int, int> StockPlanDecision { get; set; }
    public static Action<uint, Entity, Resource, int, uint, string> StockRetry { get; set; }
    public static Action<uint, Entity, Entity, Resource, string> StockSkip { get; set; }
    public static Action<uint, Entity, Entity, Resource, int, string> RouteOutcome { get; set; }
}

public sealed partial class NativeTradeGate : GameSystemBase
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly Dictionary<Entity, int> ranks = new();
    private readonly Dictionary<Entity, Entity> properties = new();
    private readonly Dictionary<(Entity Owner, Resource Goods, bool Buy), BriarRuntime.TradeRule> rules = new();
    private readonly Dictionary<(Entity Owner, Resource Goods), bool> volumeRules = new();
    private readonly NativeTradeWaits waits = new();
    private int policyRevision = -1;
    private readonly HashSet<Entity> traced = new();
    private FieldInfo setupItems;
    private FieldInfo setupDependency;
    private PathfindSetupSystem setup;
    private SimulationSystem simulation;
    private RankedTradePaths rankedPaths;
    private NativeOrderFlow orders;
    private NativeStockRefill stockRefill;
    private NativePartialStorageCandidates partialStorage;
    private NativeCompanyPartialSearch partialCompany;
    private Func<SetupTargetType, Entity, Entity, Resource, int, bool> importPolicy;
    private bool faulted;
    private bool setupSyncTraced;
    private bool commitTraced;
    private bool partialStorageFaulted;
    private bool partialCompanyFaulted;

    internal int TakePartialStorageLimit(Entity requester, Entity partner, Resource goods, int signedAmount,
        out int originalAmount)
    {
        originalAmount = signedAmount;
        return partialStorage?.TakeLimit(requester, partner, goods, signedAmount, out originalAmount) ?? 0;
    }

    internal void ObserveDirectStorageCommit(Entity seller, Entity buyer, Resource goods) =>
        ObserveTradeCommit(seller, buyer, goods);

    internal void ObserveTradeCommit(Entity seller, Entity buyer, Resource goods)
    {
        FinishWait(seller, goods, buying: false);
        FinishWait(buyer, goods, buying: true);
    }

    private void FinishWait(Entity actor, Resource goods, bool buying)
    {
        var property = BriarRuntime.Property(actor);
        if (orders?.KeepsWait(property, goods, buying) != true)
            waits.Complete(property, goods, buying);
    }

    internal bool HasCheckoutWork => simulation != null &&
        (orders?.HasOrders == true || waits.HasAnyWait(simulation.frameIndex));

    internal bool HasTradeWait(Entity seller, Entity buyer, Resource goods) =>
        waits.HasWait(BriarRuntime.Property(seller), goods, buying: false) ||
        waits.HasWait(BriarRuntime.Property(buyer), goods, buying: true);

    internal bool IsTrackedOrder(Entity carrier, Resource goods) => orders?.IsTracked(carrier, goods) == true;

    internal bool OwnsStorageOrder(Entity carrier, Resource goods, int signedAmount) =>
        orders?.OwnsStock(carrier, goods, signedAmount) == true;

    internal bool UsesCompanyPartial(Entity carrier, Resource goods) => orders?.UsesCompanyPartial(carrier, goods) == true;

    internal void TrackResolvedCompanyPartial(Entity carrier, Entity payer, Resource goods, int amount) =>
        orders?.Track(carrier, payer, BriarRuntime.Property(payer), goods, buying: true,
            SetupTargetType.ResourceSeller, amount, BriarRuntime.PolicyRevision, simulation.frameIndex,
            fallbackAt: null, ownedStock: false, companyPartial: true);

    internal bool CanStopStorageSetup(Entity carrier, Entity property, Resource goods, int signedAmount) =>
        Enabled && !faulted && rankedPaths != null && !rankedPaths.HasActiveCarrier(carrier) &&
        orders?.HasOwnerOrCarrier(carrier, property, goods, buying: true) == false &&
        (stockRefill ??= World.GetExistingSystemManaged<NativeStockRefill>())?
            .OwnsPathRequest(carrier, goods, signedAmount, simulation.frameIndex) != true;

    internal bool CanReopenRoadOrder(Entity carrier, Resource goods, int amount, uint frame)
    {
        if (!Enabled || faulted || BriarRuntime.SteeringPaused || amount <= 0 || rankedPaths == null || orders == null ||
            rankedPaths.HasActiveCarrier(carrier))
            return false;
        var property = BriarRuntime.Property(carrier);
        return property != Entity.Null && !orders.HasOwnerOrCarrier(carrier, property, goods, buying: true) &&
            BriarRuntime.CaptureTradePolicy(property, goods, buy: true).AllowsRemainder(ownedStock: false) &&
            (stockRefill ??= World.GetExistingSystemManaged<NativeStockRefill>())?
                .OwnsCheckoutRequest(carrier, goods, -amount, frame) != true;
    }

    internal bool TrackRoadReopen(Entity carrier, Resource goods, int amount, uint frame)
    {
        var property = BriarRuntime.Property(carrier);
        bool ownedStock = DiagnosticStages.SavedStockOrdersEnabled &&
            BriarRuntime.PlanStock(property, goods).Mode == StockOrderSource.SavedRules;
        orders.Track(carrier, carrier, property, goods, buying: true, SetupTargetType.StorageTransfer,
            -amount, BriarRuntime.PolicyRevision, frame, fallbackAt: null, ownedStock);
        return orders.IsTracked(carrier, goods);
    }

    internal bool BlocksBooking(Entity carrier, Entity seller, Entity buyer, Resource goods) =>
        orders?.BlocksCheckout(carrier, BriarRuntime.Property(seller), goods, buying: false) == true ||
        orders?.BlocksCheckout(carrier, BriarRuntime.Property(buyer), goods, buying: true) == true;

    internal bool ContinueRejectedOrder(Entity carrier, Entity partner, Resource goods) =>
        orders?.ContinueRejected(carrier, goods, partner, simulation.frameIndex) == true;

    internal void AbortRejectedOrder(Entity carrier, Resource goods) => orders?.AbortRejected(carrier, goods);

    internal bool HoldExhaustedOrder(Entity carrier, Resource goods) =>
        orders?.ObserveNoPartner(carrier, goods, simulation.frameIndex) == true;

    internal void WatchOrderCommit(Entity carrier, Entity partner, Resource goods) =>
        orders?.Watch(carrier, goods, partner, simulation.frameIndex);

    internal void ObserveOrderCommit(Entity carrier, Entity seller, Entity buyer, Resource goods, int booked)
    {
        if (booked > 0)
            orders?.Confirm(carrier, seller, buyer, goods, booked, simulation.frameIndex);
        ObserveTradeCommit(seller, buyer, goods);
    }

    internal static bool Verified { get; } = GameCompatibility.Verified &&
        typeof(PathfindSetupSystem).GetField("m_SetupList", PrivateInstance)?.FieldType ==
            typeof(NativeList<PathfindSetupSystem.SetupListItem>) &&
        typeof(PathfindSetupSystem).GetField("m_SetupDependencies", PrivateInstance)?.FieldType == typeof(JobHandle) &&
        RankedTradePaths.Verified;

    protected override void OnCreate()
    {
        base.OnCreate();
        if (!Verified)
        {
            Mod.Log.Error("Cargo 3 could not verify the native path candidate hook. Policy filtering and refill are disabled.");
            Enabled = false;
            return;
        }

        setup = World.GetOrCreateSystemManaged<PathfindSetupSystem>();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        orders = new NativeOrderFlow(EntityManager);
        setupItems = typeof(PathfindSetupSystem).GetField("m_SetupList", PrivateInstance);
        setupDependency = typeof(PathfindSetupSystem).GetField("m_SetupDependencies", PrivateInstance);
        rankedPaths = new RankedTradePaths(EntityManager, setup, World.GetOrCreateSystemManaged<PathfindQueueSystem>());
        rankedPaths.NoPathResult = (carrier, goods, frame) => orders.ObserveNoPartner(carrier, goods, frame);
        if (NativePartialStorageCandidates.Verified)
        {
            partialStorage = new NativePartialStorageCandidates(this, EntityManager, setup, NativeBookingAcceptance.For(World));
            rankedPaths.BeforeStorageHandoff = partialStorage.LimitWinningPath;
        }
        else
            Mod.Log.Warn("Cargo 3 could not verify the native lane lookup for partial storage candidates.");
        if (NativeCompanyPartialSearch.Verified)
            partialCompany = new NativeCompanyPartialSearch(setup, NativeBookingAcceptance.For(World));
        else
            Mod.Log.Warn("Cargo 3 could not verify the native seller discovery for partial company purchases.");
    }

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        faulted = setupSyncTraced = commitTraced = partialStorageFaulted = partialCompanyFaulted = false;
        waits.Clear();
        orders?.Clear();
        rankedPaths?.Clear();
        partialStorage?.Clear();
        partialCompany?.Reset();
        importPolicy = null;
        base.OnGamePreload(purpose, mode);
    }

    protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
    {
        base.OnGameLoadingComplete(purpose, mode);
        if (mode == GameMode.Game)
            importPolicy = ImportPolicyBridge.Bind(message => Mod.Log.Warn(message));
    }

    protected override void OnDestroy()
    {
        orders?.Clear();
        rankedPaths?.Clear();
        partialStorage?.Dispose();
        base.OnDestroy();
    }

    protected override void OnUpdate()
    {
        bool canProcess = DiagnosticStages.TradeGateEnabled && !faulted && PilotPolicies.IsReady && BriarRuntime.HasTradeWork;
        bool stockSetup = !faulted && BriarRuntime.ShouldCheckStockSetup;
        bool hasSetup = (canProcess || stockSetup || rankedPaths.HasActive) && setup.pendingRequestCount != 0;
        var frame = simulation.frameIndex;
        if (hasSetup || rankedPaths.HasPending || orders?.HasOrders == true || waits.HasAnyWait(frame))
            BriarRuntime.ObserveTradeSettings();
        if (!hasSetup && !rankedPaths.HasPending && orders?.NeedsUpdate(frame) != true &&
            !(orders?.HasOrders == true && !canProcess))
            return;

        long started = NativeEngineTiming.Begin();
        int tradeRequests = 0;
        try
        {
            orders?.Tick(frame, BriarRuntime.PolicyRevision, canProcess);
            // Claim or discard competing native result writers before applying
            // a completed private path to a requester that may have changed.
            if (hasSetup)
                ProcessSetup(canProcess, stockSetup, ref tradeRequests);
            if (rankedPaths.HasPending)
                rankedPaths.Update(frame, BriarRuntime.PolicyRevision, canProcess);
        }
        catch (Exception error)
        {
            faulted = true;
            stockRefill?.ClearRetryState();
            DiagnosticStages.Mark("TRADE_GATE_MANAGED_FAULT", $"{error.GetType().Name}: {error.Message}");
            Mod.Log.Error($"Cargo 3 trade gate stopped until the next load: {error}");
        }
        finally
        {
            NativeEngineTiming.RecordGate(started, tradeRequests);
        }
    }

    private void ProcessSetup(bool canProcess, bool stockSetup, ref int tradeRequests)
    {
        // The native queue's CompleteSetup also completes this handle before it
        // transfers these buffers into the pathfinding jobs.
        if (!setupSyncTraced)
            DiagnosticStages.Mark("TRADE_GATE_BEFORE_SETUP_SYNC");
        var dependency = (JobHandle)setupDependency.GetValue(setup);
        long waitStarted = NativeEngineTiming.Begin();
        try
        {
            dependency.Complete();
        }
        finally
        {
            NativeEngineTiming.RecordSetupWait(waitStarted);
        }
        if (!setupSyncTraced)
        {
            DiagnosticStages.Mark("TRADE_GATE_AFTER_SETUP_SYNC");
            setupSyncTraced = true;
        }
        if (setupItems.GetValue(setup) is not NativeList<PathfindSetupSystem.SetupListItem> items || !items.IsCreated || items.Length == 0)
            return;

        int itemCount = items.Length;
        int firstTradeItem = 0;
        if (!rankedPaths.HasActive)
            while (firstTradeItem < itemCount && !IsUsableTradeItem(items[firstTradeItem]))
                firstTradeItem++;
        if (firstTradeItem == itemCount)
            return;

        var manager = EntityManager;
        // EntityManager reads fence writes to their own component types. They do
        // not require completion of every simulation job in the world.
        var observer = NativeTradeTrace.Candidate;
        bool observeRoutes = NativeTradeTrace.RouteOutcome != null;
        policyRevision = BriarRuntime.PolicyRevision;
        var frame = simulation.frameIndex;
        properties.Clear();
        rules.Clear();
        volumeRules.Clear();
        rankedPaths.BeginBatch();
        partialStorage?.BeginBatch();
        partialCompany?.BeginBatch(frame);
        for (int index = firstTradeItem; index < itemCount; index++)
        {
            var item = items[index];
            if (rankedPaths.HasActive && rankedPaths.HandleOverlap(ref item, policyRevision, canProcess))
            {
                items[index] = item;
                continue;
            }
            var target = item.m_Target;
            if ((!canProcess && !stockSetup) || !IsUsableTradeItem(item))
                continue;

            var owner = target.m_Entity == Entity.Null ? item.m_Owner : target.m_Entity;
            if (target.m_Type == SetupTargetType.ResourceSeller)
            {
                if (manager.HasComponent<ResourceBuyer>(item.m_Owner))
                {
                    var payer = manager.GetComponentData<ResourceBuyer>(item.m_Owner).m_Payer;
                    if (payer != Entity.Null)
                        owner = payer;
                }
                // Resolve the economic payer first: a company-shaped carrier
                // may still represent final consumption paid by a household.
                if (IsConsumer(manager, owner) || owner != item.m_Owner && IsConsumer(manager, item.m_Owner))
                    continue;
            }

            if (owner == Entity.Null)
                continue;

            bool ownerBuys = target.m_Type == SetupTargetType.ResourceSeller ||
                (target.m_Type == SetupTargetType.StorageTransfer && target.m_Value < 0);
            int kilograms = target.m_Value == int.MinValue ? int.MaxValue : Math.Abs(target.m_Value);
            var ownerProperty = Property(owner);
            if (canProcess && orders?.BlocksSetup(item.m_Owner, ownerProperty, target.m_Resource, ownerBuys, target.m_Type,
                    target.m_Value) == true ||
                owner == item.m_Owner && orders?.IsTracked(item.m_Owner, target.m_Resource) != true &&
                BriarRuntime.ManagedVanillaBuy(owner, target.m_Type, target.m_Resource, target.m_Value, World, frame))
            {
                item.m_Buffer.Length = 0;
                items[index] = item;
                continue;
            }
            if (!canProcess)
                continue;
            bool storage = target.m_Type == SetupTargetType.StorageTransfer && owner == item.m_Owner;
            if (storage)
                partialStorage?.Forget(owner);
            bool canSupplement = storage && partialStorage != null && !partialStorageFaulted;
            bool continuedStock = canSupplement && orders?.OwnsStock(item.m_Owner, target.m_Resource, target.m_Value) == true;
            bool initialStock = canSupplement && !continuedStock &&
                (stockRefill ??= World.GetExistingSystemManaged<NativeStockRefill>())?
                .OwnsPathRequest(owner, target.m_Resource, target.m_Value, frame) == true;
            bool ownedStorage = initialStock || continuedStock;
            var ownerRule = Rule(ownerProperty, target.m_Resource, ownerBuys);
            bool companyRecovery = partialCompany != null && !partialCompanyFaulted &&
                target.m_Type == SetupTargetType.ResourceSeller && ownerRule?.RejectsAll != true &&
                (ownerRule?.HasControl == true || HasVolumeRule(ownerProperty, target.m_Resource)) &&
                (BuyerCompatibility.For(World).CanAuthorizeVanilla || BuyerCompatibility.For(World).CanAuthorize);
            if (item.m_Buffer.Length == 0 && !ownedStorage &&
                !companyRecovery && ownerRule?.HasControl != true &&
                orders?.IsTracked(item.m_Owner, target.m_Resource) != true)
                continue;
            int originalCount = item.m_Buffer.Length;
            bool earlyDispatched = (originalCount == 0 || EarlyClosedStorage.CaptureEnabled) &&
                EarlyClosedStorage.WasStopped(setup, item);
            bool stoppedBeforeCandidates = originalCount == 0 && earlyDispatched;
            if (ownedStorage && Rule(Property(owner), target.m_Resource, ownerBuys)?.RejectsAll != true)
            {
                try
                {
                    if (partialStorage.Add(ref item, owner, ownerBuys, kilograms,
                            partner => PermitsPartialStorage(owner, partner, target.m_Resource, ownerBuys)))
                        items[index] = item; // The grown buffer is owned by the native action from here.
                }
                catch (Exception error)
                {
                    partialStorageFaulted = true;
                    stockRefill?.ClearRetryState();
                    Mod.Log.Warn($"Cargo 3 partial storage discovery stopped until the next load: {error}");
                }
            }
            tradeRequests++;
            if (Filter(ref item, items, owner, ownerBuys, kilograms, frame, observer, originalCount, ownedStorage,
                initialStock || observeRoutes, out bool policyEvaluated, out string emptyReason))
            {
                items[index] = item;
                if (!commitTraced)
                {
                    DiagnosticStages.Mark("TRADE_GATE_AFTER_BUFFER_WRITE");
                    commitTraced = true;
                }
            }
            EarlyClosedStorage.ObserveClosedCandidates(item, ownerProperty, originalCount, earlyDispatched);
            if (stoppedBeforeCandidates)
                emptyReason = "hard_policy";
            if (initialStock)
            {
                bool hardRejection = !partialStorageFaulted && emptyReason == "hard_policy";
                TradeCounterpartyPolicies retryScope = null;
                if (hardRejection && !stoppedBeforeCandidates && ownerRule?.RejectsAll != true)
                {
                    retryScope = new TradeCounterpartyPolicies(target.m_Resource, ownerBuys);
                    foreach (var partner in ranks.Keys)
                        retryScope.Add(Property(partner));
                }
                stockRefill.ObserveInitialPathSetup(owner, target.m_Resource, target.m_Value, frame,
                    hardRejection, retryScope);
            }
            if (companyRecovery && item.m_Buffer.Length == 0 &&
                partialCompany.Enqueue(index, item, owner, originalCount))
                continue;
            if (observeRoutes && policyEvaluated)
                ObserveRoute(item, owner, kilograms, ownerBuys, frame, emptyReason, originalCount);
        }
        if (partialCompany == null || partialCompanyFaulted || partialCompany.Pending.Count == 0)
            return;
        long partialStarted = NativeEngineTiming.Begin();
        try
        {
            partialCompany.Discover(items, (probe, seller) =>
                PermitsPartialStorage(probe.Owner, seller, items[probe.Index].m_Target.m_Resource, buyerInitiated: true));
        }
        catch (Exception error)
        {
            partialCompanyFaulted = true;
            foreach (var probe in partialCompany.Pending)
            {
                var failed = items[probe.Index];
                failed.m_Buffer.Length = 0;
                items[probe.Index] = failed;
            }
            Mod.Log.Warn($"Cargo 3 partial company seller discovery stopped until the next load: {error}");
        }
        int eligiblePartials = 0;
        foreach (var probe in partialCompany.Pending)
        {
            var item = items[probe.Index];
            var current = item.m_Target;
            string empty = probe.OriginalCandidates == 0 ? "native_empty" : "dynamic_or_mixed";
            if (item.m_Buffer.Length != 0 && Filter(ref item, items, probe.Owner, ownerBuys: true, current.m_Value, frame, observer,
                originalCount: 0, ownedStorage: false, observeRoutes, out _, out empty, companyPartial: true))
                items[probe.Index] = item;
            partialCompany.ObserveResult(probe, current.m_Resource, item.m_Buffer.Length != 0);
            if (item.m_Buffer.Length != 0)
                eligiblePartials++;
            if (observeRoutes)
                ObserveRoute(item, probe.Owner, current.m_Value, true, frame, empty, probe.OriginalCandidates);
        }
        NativeEngineTiming.RecordCompanyPartial(partialStarted, partialCompany.Pending.Count, eligiblePartials);
    }

    private static void ObserveRoute(PathfindSetupSystem.SetupListItem item, Entity owner, int kilograms,
        bool ownerBuys, uint frame, string emptyReason, int originalCount)
    {
        var target = item.m_Target;
        if (item.m_Buffer.Length == 0)
            NativeRouteOutcomeSystem.RecordNoEligible(frame, item.m_Owner, owner, target.m_Resource,
                kilograms, ownerBuys, target.m_Type, emptyReason, originalCount);
        else
            NativeRouteOutcomeSystem.Track(frame, item.m_Owner, owner, target.m_Resource,
                kilograms, ownerBuys, target.m_Type);
    }

    private static bool IsUsableTradeItem(PathfindSetupSystem.SetupListItem item) =>
        IsTradeTarget(item.m_Target) && PilotPolicies.HasRelevantResource(item.m_Target.m_Resource) &&
        item.m_Buffer.IsCreated && item.m_Buffer.Length <= item.m_Buffer.Capacity;

    private static bool IsConsumer(EntityManager manager, Entity actor) => actor != Entity.Null &&
        (manager.HasComponent<Citizen>(actor) || manager.HasComponent<Household>(actor));

    internal static bool IsTradeTarget(SetupQueueTarget target) =>
        target.m_Resource != Resource.NoResource && target.m_Value != 0 && IsTradeTargetType(target.m_Type);

    internal static bool IsTradeTargetType(SetupTargetType kind) =>
        kind is SetupTargetType.ResourceSeller or SetupTargetType.ResourceExport or SetupTargetType.StorageTransfer;

    private bool PermitsPartialStorage(Entity owner, Entity partner, Resource goods, bool buyerInitiated)
    {
        var ownerProperty = Property(owner);
        var partnerProperty = Property(partner);
        return (Rule(ownerProperty, goods, buyerInitiated)?.Rank(partner, partnerProperty, waiting: false) ?? 0) >= 0 &&
            (Rule(partnerProperty, goods, !buyerInitiated)?.Rank(owner, ownerProperty, waiting: false) ?? 0) >= 0;
    }

    private bool Filter(ref PathfindSetupSystem.SetupListItem item, NativeList<PathfindSetupSystem.SetupListItem> items,
        Entity owner, bool ownerBuys, int kilograms, uint frame,
        Action<uint, Entity, Entity, Resource, int, string> observer, int originalCount, bool ownedStorage,
        bool classifyEmpty, out bool policyEvaluated, out string emptyReason, bool companyPartial = false)
    {
        if (observer != null)
            traced.Clear();

        var target = item.m_Target;
        var goods = target.m_Resource;
        var importActor = target.m_Entity == Entity.Null ? item.m_Owner : target.m_Entity;
        var buffer = item.m_Buffer;
        int candidateCount = buffer.Length;
        emptyReason = classifyEmpty && candidateCount == 0 ? "native_empty" : null;
        bool supplemented = candidateCount > originalCount;
        var ownerProperty = Property(owner);
        var ownerRule = Rule(ownerProperty, goods, ownerBuys);
        bool ownerVolume = HasVolumeRule(ownerProperty, goods);
        policyEvaluated = ownerRule != null || ownerVolume;
        bool rejectsAll = ownerRule?.RejectsAll == true;
        if (!rejectsAll)
            ranks.Clear();
        int waitMinutes = ownerRule?.WaitMinutes ?? 0;
        uint orderDeadline = 0;
        bool hasOrders = orders?.HasOrders == true;
        bool existingDeadline = hasOrders && orders.TryGetOrderDeadline(item.m_Owner, goods, out orderDeadline);
        bool ownerWaiting = existingDeadline
            ? unchecked((int)(frame - orderDeadline)) < 0
            : waitMinutes > 0 && waits.IsHolding(ownerProperty, goods, ownerBuys, waitMinutes, frame);
        bool onlyHardRejections = classifyEmpty && candidateCount > 0 && !ownerWaiting;
        bool hasReject = false;
        int bestRank = int.MaxValue;
        int worstRank = 0;
        for (int i = 0; i < candidateCount; i++)
        {
            var partner = buffer[i].m_Target;
            if (partner == Entity.Null)
            {
                onlyHardRejections = false;
                continue;
            }
            if (rejectsAll)
            {
                hasReject = true;
                break;
            }
            if (ranks.ContainsKey(partner))
                continue;

            var partnerProperty = Property(partner);
            int rank = ownerRule?.Rank(partner, partnerProperty, ownerWaiting) ?? 0;
            bool hardRejection = rank < 0 && !ownerWaiting;
            if (rank >= 0 && hasOrders && (orders.WasTried(item.m_Owner, partner) ||
                orders.Blocks(item.m_Owner, partnerProperty, goods, !ownerBuys)))
            {
                rank = -1;
                policyEvaluated = true;
            }
            var partnerRule = rank >= 0 ? Rule(partnerProperty, goods, !ownerBuys) : null;
            if (partnerRule != null)
            {
                policyEvaluated = true;
                int partnerWaitMinutes = partnerRule.WaitMinutes;
                bool partnerWaiting = partnerWaitMinutes > 0 &&
                    waits.IsHolding(partnerProperty, goods, !ownerBuys, partnerWaitMinutes, frame);
                int partnerRank = partnerRule.Rank(owner, ownerProperty, partnerWaiting);
                hardRejection = partnerRank < 0 && !partnerWaiting;
                rank = TradePreference.RouteRank(rank, partnerRank);
            }
            if (rank >= 0 && importPolicy?.Invoke(target.m_Type, importActor, partner, goods, target.m_Value) == true)
            {
                rank = -1;
                policyEvaluated = true;
                if (observer != null && traced.Add(partner))
                    Trace(observer, owner, partner, ownerBuys, goods, kilograms, "candidate_removed_import_policy");
            }
            if (rank >= 0 && (ownerVolume || HasVolumeRule(partnerProperty, goods)))
            {
                policyEvaluated = true;
                if (!NativeBookingAcceptance.CanCandidateTrade(EntityManager, owner, partner, goods, kilograms, ownerBuys))
                {
                    rank = -1;
                    if (observer != null && traced.Add(partner))
                        Trace(observer, owner, partner, ownerBuys, goods, kilograms, "candidate_removed_volume");
                }
            }
            ranks.Add(partner, rank);
            if (rank < 0)
            {
                hasReject = true;
                onlyHardRejections &= hardRejection;
            }
            else
            {
                bestRank = Math.Min(bestRank, rank);
                worstRank = Math.Max(worstRank, rank);
            }
        }
        if (classifyEmpty && candidateCount > 0 && bestRank == int.MaxValue)
            emptyReason = onlyHardRejections ? "hard_policy" : "dynamic_or_mixed";

        bool wouldTrack = !rejectsAll && (bestRank != int.MaxValue || ownerWaiting) &&
            (ownerRule?.HasControl == true || ownerVolume);
        bool hasLowerTiers = worstRank > bestRank;
        bool protectSupplemented = supplemented && bestRank != int.MaxValue;
        TradeCounterpartyPolicies candidates = null;
        if (!rejectsAll && (wouldTrack || hasLowerTiers || protectSupplemented))
        {
            candidates = new TradeCounterpartyPolicies(goods, ownerBuys);
            foreach (var partner in ranks.Keys)
                candidates.Add(Property(partner));
        }
        if (wouldTrack)
        {
            uint? fallbackAt = ownerWaiting && waits.TryGetDeadline(ownerProperty, goods, ownerBuys, waitMinutes, out uint due)
                ? due : null;
            orders?.Track(item.m_Owner, owner, ownerProperty, goods, ownerBuys, target.m_Type, target.m_Value,
                policyRevision, frame, fallbackAt, ownedStorage, companyPartial, candidates: candidates);
        }
        if (!hasReject && !hasLowerTiers && !protectSupplemented)
            return false;

        if (!commitTraced)
            DiagnosticStages.Mark("TRADE_GATE_BEFORE_BUFFER_WRITE");
        bool ranked = false;
        if (hasLowerTiers || protectSupplemented)
        {
            var lowerTiers = new SortedDictionary<int, List<PathTarget>>();
            for (int i = 0; i < candidateCount; i++)
            {
                var leg = buffer[i];
                if (!ranks.TryGetValue(leg.m_Target, out int rank) || rank <= bestRank)
                    continue;
                if (!lowerTiers.TryGetValue(rank, out var tier))
                    lowerTiers.Add(rank, tier = new());
                tier.Add(leg);
            }
            var preparation = rankedPaths.Start(ref item, items, lowerTiers, policyRevision, frame, candidates: candidates);
            if (preparation == RankedTradePaths.StartResult.Superseded)
            {
                policyEvaluated = false;
                return true;
            }
            if (protectSupplemented && preparation == RankedTradePaths.StartResult.Unsupported)
            {
                // An ordinary result writer cannot safely carry the supplemental cap.
                // Restore the original native endpoints and evaluate only those.
                buffer.Length = originalCount;
                item.m_Buffer = buffer;
                partialStorage?.Forget(owner);
                Filter(ref item, items, owner, ownerBuys, kilograms, frame, observer, originalCount, false,
                    classifyEmpty, out policyEvaluated, out emptyReason);
                if (item.m_Buffer.Length == 0 && classifyEmpty)
                    emptyReason = "dynamic_or_mixed";
                return true;
            }
            ranked = preparation == RankedTradePaths.StartResult.Started;
        }

        int kept = 0;
        for (int i = 0; i < candidateCount; i++)
        {
            var leg = buffer[i];
            int rank = -1;
            if (rejectsAll ? leg.m_Target != Entity.Null : ranks.TryGetValue(leg.m_Target, out rank))
            {
                if (rank < 0)
                {
                    if (observer != null && traced.Add(leg.m_Target))
                        Trace(observer, owner, leg.m_Target, ownerBuys, goods, kilograms, "candidate_removed_policy");
                    continue;
                }

                // Unsupported native action shapes get only their best tier;
                // combining tiers here would let path cost override priority.
                if (hasLowerTiers && rank > bestRank)
                {
                    if (ranked && observer != null && traced.Add(leg.m_Target))
                        Trace(observer, owner, leg.m_Target, ownerBuys, goods, kilograms, "candidate_ranked_fallback");
                    continue;
                }
            }

            if (kept != i)
                buffer[kept] = leg;
            kept++;
        }

        if (kept != candidateCount)
            buffer.Length = kept;
        if (kept != 0)
            emptyReason = null;
        item.m_Buffer = buffer;
        return true;
    }

    private Entity Property(Entity entity)
    {
        if (properties.TryGetValue(entity, out var property))
            return property;
        property = BriarRuntime.Property(entity);
        properties.Add(entity, property);
        return property;
    }

    private BriarRuntime.TradeRule Rule(Entity property, Resource goods, bool buy)
    {
        var key = (property, goods, buy);
        if (rules.TryGetValue(key, out var rule))
            return rule;
        rule = BriarRuntime.CandidateRule(property, goods, buy);
        rules.Add(key, rule);
        return rule;
    }

    private bool HasVolumeRule(Entity property, Resource goods)
    {
        var key = (property, goods);
        if (volumeRules.TryGetValue(key, out bool hasRule))
            return hasRule;
        hasRule = BriarRuntime.VolumeRule(property, goods) != null || BriarRuntime.StockMinimumOrder(property, goods) > 0;
        volumeRules.Add(key, hasRule);
        return hasRule;
    }

    private void Trace(Action<uint, Entity, Entity, Resource, int, string> observer, Entity owner,
        Entity partner, bool ownerBuys, Resource goods, int kilograms, string reason)
    {
        if (observer == null)
            return;
        try
        {
            observer(simulation.frameIndex, ownerBuys ? partner : owner, ownerBuys ? owner : partner,
                goods, kilograms, reason);
        }
        catch (Exception error)
        {
            NativeTradeTrace.Candidate = null;
            Mod.Log.Warn($"Cargo 3 disabled its candidate measurement observer: {error.Message}");
        }
    }
}
