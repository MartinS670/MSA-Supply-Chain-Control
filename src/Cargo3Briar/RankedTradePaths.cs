using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;

namespace Cargo3.Briar;

// One native request remains pending while its reachable preference tier is found.
// Only mixed-tier requests use a private result carrier and additional path searches.
internal sealed class RankedTradePaths
{
    private const uint SlotGraceFrames = 128;
    private const PathFlags SimpleCompanionFlags = PathFlags.Pending;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly FieldInfo SetupActions = typeof(PathfindSetupSystem).GetField("m_ActionList", Instance);
    private static readonly Type ActionItem = SetupActions?.FieldType.GetGenericArguments() is { Length: 1 } arguments
        ? arguments[0] : null;
    private static readonly FieldInfo ActionOwner = ActionItem?.GetField("m_Owner", Instance);
    private static readonly FieldInfo ActionData = ActionItem?.GetField("m_Action", Instance);
    private static readonly FieldInfo ActionFrame = ActionItem?.GetField("m_ResultFrame", Instance);
    private static readonly FieldInfo ActionSystem = ActionItem?.GetField("m_System", Instance);

    internal static bool Verified => typeof(IList).IsAssignableFrom(SetupActions?.FieldType) &&
        ActionOwner?.FieldType == typeof(Entity) &&
        ActionData?.FieldType == typeof(PathfindAction) && ActionFrame?.FieldType == typeof(uint) &&
        ActionSystem?.FieldType == typeof(object);

    private readonly EntityManager manager;
    private readonly PathfindQueueSystem queue;
    private readonly PathfindSetupSystem setup;
    private readonly EntityArchetype resultArchetype;
    private readonly Dictionary<(int Action, bool Start), int> setupIndex = new();
    private readonly Dictionary<Entity, int> setupByOwner = new();
    private readonly Dictionary<Entity, Search> activeCarriers = new();
    private readonly List<Search> searches = new();
    private readonly Stack<Entity> availableResults = new();
    private int[] nextSetup = Array.Empty<int>();
    private IList batchActions;
    private bool setupIndexed;

    internal enum StartResult { Unsupported, Started, Superseded }

    private enum Slot { Awaiting, Pending, Foreign }

    private sealed class Search
    {
        internal Entity Carrier;
        internal Entity ResultCarrier;
        internal Entity Payer;
        internal int Amount;
        internal Resource Goods;
        internal SetupTargetType Kind;
        internal bool CandidateIsStart;
        internal PathfindParameters Parameters;
        internal SetupTargetType OriginType;
        internal SetupTargetType DestinationType;
        internal PathTarget[] Opposite;
        internal List<PathTarget>[] RemainingTiers;
        internal int NextTier;
        internal (int Policy, int Options) PolicyVersion;
        internal Entity OwnerProperty;
        internal BriarRuntime.TradePolicyStamp OwnerPolicy;
        internal TradeCounterpartyPolicies Candidates;
        internal uint ResultFrame;
        internal uint SlotDeadline;
        internal bool HasPendingSlot;
        internal object System;
    }

    internal RankedTradePaths(EntityManager manager, PathfindSetupSystem setup, PathfindQueueSystem queue)
    {
        this.manager = manager;
        this.setup = setup;
        this.queue = queue;
        // The native save query excludes LivePath. These entities have neither a
        // Segment nor a route and are addressed only by the native result job.
        resultArchetype = manager.CreateArchetype(typeof(Game.Routes.LivePath),
            typeof(PathInformation), typeof(PathElement));
    }

    internal bool HasPending => searches.Count != 0;
    internal bool HasActive => activeCarriers.Count != 0;
    internal bool HasActiveCarrier(Entity carrier) => activeCarriers.ContainsKey(carrier);
    internal Action<Entity, Entity, Resource, int> BeforeStorageHandoff { get; set; }
    internal Action<Entity, Resource, uint> NoPathResult { get; set; }

    internal void BeginBatch()
    {
        batchActions = null;
        setupIndexed = false;
    }

    internal bool HandleOverlap(ref PathfindSetupSystem.SetupListItem item, int revision, bool enabled)
    {
        if (!activeCarriers.TryGetValue(item.m_Owner, out var previous))
            return false;
        if (!TryGetNativeAction(item, out var action))
            return true; // The action already has a private or null result owner.
        var slot = ReadSlot(previous.Carrier);
        if (!TryGetCommercialAction(action, out _) || !enabled || !PolicyIsCurrent(previous, revision) ||
            !HasSameRequest(previous) || slot == Slot.Foreign || previous.HasPendingSlot && slot != Slot.Pending)
        {
            // A new native action can now own the result slot. The old private
            // result remains isolated until its job finishes.
            ReleaseOwner(previous);
            return false;
        }

        if (!NativeTradeGate.IsTradeTargetType(item.m_Target.m_Type))
        {
            var data = ((PathfindAction)ActionData.GetValue(action)).readOnlyData;
            // Setup items are sorted by target type. A fixed endpoint can
            // arrive before the item that identifies a different trade.
            if ((data.m_OriginType != previous.Kind && NativeTradeGate.IsTradeTargetType(data.m_OriginType)) ||
                (data.m_DestinationType != previous.Kind && NativeTradeGate.IsTradeTargetType(data.m_DestinationType)))
                return false;
        }
        if (IsDifferentLiveTrade(item, previous.Kind))
        {
            ReleaseOwner(previous);
            DiagnosticStages.Mark("RANKED_PATH_REPLACED");
            return false;
        }
        if (!previous.HasPendingSlot && slot == Slot.Pending)
        {
            // An earlier search could not yet tie its action to the game's
            // component. A newly observed action with a real Pending slot wins.
            ReleaseOwner(previous);
            return false;
        }

        Discard(ref item, action);
        return true;
    }

    internal StartResult Start(ref PathfindSetupSystem.SetupListItem item,
        NativeList<PathfindSetupSystem.SetupListItem> items,
        SortedDictionary<int, List<PathTarget>> lowerTiers, int revision, uint frame,
        TradeCounterpartyPolicies candidates = null)
    {
        if (!TryGetNativeAction(item, out var actionItem))
            return Unsupported("ACTION_OWNER", "the native action has changed requester");
        if (!TryGetCommercialAction(actionItem, out var kind) || kind != item.m_Target.m_Type)
            return Unsupported("WRITER", "the setup action is not a verified single-result commercial request");
        var slot = ReadSlot(item.m_Owner);
        if (slot == Slot.Foreign)
            return Unsupported("RESULT_SHAPE", "the requester carries another path state or a multi-result buffer");

        IndexSetup(items);

        if (!setupIndex.TryGetValue((item.m_ActionIndex, !item.m_ActionStart), out int oppositeIndex))
            return Unsupported("OPPOSITE_MISSING", "the native search is missing its fixed endpoint");
        var opposite = items[oppositeIndex];
        if (opposite.m_Owner != item.m_Owner || !opposite.m_Buffer.IsCreated || opposite.m_Buffer.Length == 0 ||
            NativeTradeGate.IsTradeTarget(opposite.m_Target))
            return Unsupported("OPPOSITE_TYPE", "the native search does not have a single variable trade endpoint");
        for (int index = setupByOwner[item.m_Owner]; index >= 0; index = nextSetup[index])
        {
            var competing = items[index];
            if (competing.m_ActionIndex == item.m_ActionIndex || !TryGetNativeAction(competing, out var competitor))
                continue;
            if (!TryGetCommercialAction(competitor, out _))
                return Unsupported("COMPETING_WRITER", "another system has a result for this requester");
            if (competing.m_ActionIndex <= item.m_ActionIndex || !IsDifferentLiveTrade(competing, item.m_Target.m_Type))
                continue;
            Discard(ref item, actionItem);
            return StartResult.Superseded;
        }

        var data = ((PathfindAction)ActionData.GetValue(actionItem)).readOnlyData;
        var search = new Search
        {
            Carrier = item.m_Owner,
            Goods = item.m_Target.m_Resource,
            Kind = item.m_Target.m_Type,
            CandidateIsStart = item.m_ActionStart,
            Parameters = data.m_Parameters,
            OriginType = data.m_OriginType,
            DestinationType = data.m_DestinationType,
            Opposite = new PathTarget[opposite.m_Buffer.Length],
            RemainingTiers = new List<PathTarget>[lowerTiers.Count],
            PolicyVersion = (revision, BriarRuntime.TradePolicyVersion.Options),
            Candidates = candidates,
            ResultFrame = (uint)ActionFrame.GetValue(actionItem),
            SlotDeadline = unchecked(frame + SlotGraceFrames),
            HasPendingSlot = slot == Slot.Pending,
            System = ActionSystem.GetValue(actionItem)
        };
        if (!ReadRequest(search.Carrier, search.Kind, search.Goods, out search.Payer, out search.Amount) ||
            search.Amount != item.m_Target.m_Value)
            return Unsupported("REQUEST_CHANGED", "the economic request has already changed");
        search.OwnerProperty = OwnerProperty(search);
        search.OwnerPolicy = BriarRuntime.CaptureTradePolicy(search.OwnerProperty, search.Goods, OwnerBuys(search));
        for (int i = 0; i < search.Opposite.Length; i++)
            search.Opposite[i] = opposite.m_Buffer[i];
        lowerTiers.Values.CopyTo(search.RemainingTiers, 0);

        search.ResultCarrier = GetResultCarrier();
        ActionOwner.SetValue(actionItem, search.ResultCarrier);
        batchActions[item.m_ActionIndex] = actionItem;
        searches.Add(search);
        activeCarriers.Add(search.Carrier, search);

        // An earlier item in this batch may already have taken the ordinary
        // single-tier path. Null its result owner before the native queue runs.
        for (int index = setupByOwner[search.Carrier]; index >= 0; index = nextSetup[index])
        {
            var competing = items[index];
            if (competing.m_ActionIndex == item.m_ActionIndex || !TryGetNativeAction(competing, out var action))
                continue;
            Discard(ref competing, action);
            items[index] = competing;
        }
        return StartResult.Started;
    }

    private void IndexSetup(NativeList<PathfindSetupSystem.SetupListItem> items)
    {
        if (setupIndexed)
            return;
        setupIndex.Clear();
        setupByOwner.Clear();
        if (nextSetup.Length < items.Length)
            Array.Resize(ref nextSetup, Math.Max(items.Length, nextSetup.Length * 2));
        for (int i = 0; i < items.Length; i++)
        {
            var member = items[i];
            setupIndex[(member.m_ActionIndex, member.m_ActionStart)] = i;
            nextSetup[i] = setupByOwner.TryGetValue(member.m_Owner, out int prior) ? prior : -1;
            setupByOwner[member.m_Owner] = i;
        }
        setupIndexed = true;
    }

    private bool TryGetNativeAction(PathfindSetupSystem.SetupListItem item, out object action)
    {
        batchActions ??= SetupActions.GetValue(setup) as IList;
        action = batchActions != null && (uint)item.m_ActionIndex < (uint)batchActions.Count
            ? batchActions[item.m_ActionIndex] : null;
        return action != null && (Entity)ActionOwner.GetValue(action) == item.m_Owner;
    }

    private static bool TryGetCommercialAction(object action, out SetupTargetType kind)
    {
        var data = ((PathfindAction)ActionData.GetValue(action)).readOnlyData;
        bool startsTrade = NativeTradeGate.IsTradeTargetType(data.m_OriginType);
        kind = startsTrade ? data.m_OriginType : data.m_DestinationType;
        if (startsTrade == NativeTradeGate.IsTradeTargetType(data.m_DestinationType) ||
            (data.m_Parameters.m_PathfindFlags &
                (PathfindFlags.MultipleOrigins | PathfindFlags.MultipleDestinations)) != 0)
            return false;
        var system = ActionSystem.GetValue(action)?.GetType();
        return kind switch
        {
            SetupTargetType.ResourceSeller => system == typeof(ResourceBuyerSystem) ||
                system != null && BuyerCompatibility.IsVerifiedRpfType(system),
            SetupTargetType.ResourceExport => system == typeof(ResourceExporterSystem),
            SetupTargetType.StorageTransfer => system == typeof(StorageTransferSystem),
            _ => false
        };
    }

    private void Discard(ref PathfindSetupSystem.SetupListItem item, object action)
    {
        // The native queue handles an empty endpoint without graph traversal
        // and owns disposal of both buffers. Its result writer ignores null.
        ActionOwner.SetValue(action, Entity.Null);
        batchActions[item.m_ActionIndex] = action;
        if (item.m_Buffer.IsCreated)
            item.m_Buffer.Length = 0;
        DiagnosticStages.Mark("RANKED_PATH_OVERLAP_HANDLED");
    }

    internal void Update(uint frame, int revision, bool enabled)
    {
        for (int i = searches.Count - 1; i >= 0; i--)
        {
            var search = searches[i];
            bool ownsSlot = false;
            if (search.Carrier != Entity.Null)
            {
                bool sameRequest = HasSameRequest(search);
                var slot = sameRequest ? ReadSlot(search.Carrier) : Slot.Foreign;
                if (slot == Slot.Foreign || slot == Slot.Awaiting && (search.HasPendingSlot ||
                    unchecked((int)(frame - search.SlotDeadline)) >= 0))
                {
                    if (!search.HasPendingSlot && slot == Slot.Awaiting)
                        DiagnosticStages.Mark("RANKED_PATH_SLOT_NOT_PUBLISHED");
                    // A foreign companion can appear without a replacement
                    // setup. Release only the canonical placeholder that
                    // belongs to this captured request, leaving its other
                    // path owner and buffers untouched.
                    if (sameRequest && search.HasPendingSlot && HasCommercialPlaceholder(search.Carrier))
                        manager.SetComponentData(search.Carrier, NoPath());
                    ReleaseOwner(search);
                }
                else if (slot == Slot.Pending)
                {
                    search.HasPendingSlot = ownsSlot = true;
                    if (!enabled || !PolicyIsCurrent(search, revision))
                    {
                        FinishFailure(search);
                        ReleaseOwner(search);
                    }
                }
            }
            if (unchecked((int)(frame - search.ResultFrame)) < 0)
                continue;
            if (!manager.Exists(search.ResultCarrier))
            {
                if (search.Carrier != Entity.Null && ownsSlot)
                    FinishFailure(search);
                ReleaseOwner(search);
                searches.RemoveAt(i);
                continue;
            }

            var result = manager.GetComponentData<PathInformation>(search.ResultCarrier);
            if ((result.m_State & PathFlags.Pending) != 0)
                continue;

            if (search.Carrier == Entity.Null)
            {
                Retire(i);
                continue;
            }
            if (!ownsSlot)
                continue;

            var partner = search.CandidateIsStart ? result.m_Origin : result.m_Destination;
            if (partner != Entity.Null && (result.m_State &
                (PathFlags.Failed | PathFlags.Obsolete | PathFlags.CachedObsolete)) == 0)
            {
                Finish(search, result, copyPath: true);
                Retire(i);
                continue;
            }

            if (search.NextTier == search.RemainingTiers.Length)
            {
                FinishFailure(search);
                NoPathResult?.Invoke(search.Carrier, search.Goods, frame);
                Retire(i);
                continue;
            }

            try { Enqueue(search, frame); }
            catch (Exception error)
            {
                DiagnosticStages.Mark("RANKED_PATH_ENQUEUE_FAILED", error.Message);
                FinishFailure(search);
                Retire(i);
            }
        }
    }

    private bool HasSameRequest(Search search) =>
        ReadRequest(search.Carrier, search.Kind, search.Goods, out Entity payer, out int amount) &&
        search.Payer == payer && search.Amount == amount && search.OwnerProperty == OwnerProperty(search);

    private static Entity OwnerProperty(Search search) =>
        BriarRuntime.Property(search.Payer == Entity.Null ? search.Carrier : search.Payer);

    private static bool OwnerBuys(Search search) => search.Kind == SetupTargetType.ResourceSeller ||
        search.Kind == SetupTargetType.StorageTransfer && search.Amount < 0;

    private static bool PolicyIsCurrent(Search search, int revision)
    {
        var version = (revision, BriarRuntime.TradePolicyVersion.Options);
        if (search.PolicyVersion == version)
            return true;
        if (!search.OwnerPolicy.Equals(BriarRuntime.CaptureTradePolicy(search.OwnerProperty,
                search.Goods, OwnerBuys(search))) || search.Candidates?.IsCurrent() == false)
            return false;
        search.PolicyVersion = version;
        return true;
    }

    private Slot ReadSlot(Entity carrier)
    {
        if (manager.HasComponent<PathOwner>(carrier))
        {
            var owner = manager.GetComponentData<PathOwner>(carrier);
            if (owner.m_ElementIndex != 0 || (owner.m_State & ~SimpleCompanionFlags) != 0)
                return Slot.Foreign;
        }
        if (manager.HasBuffer<PathInformations>(carrier))
        {
            var results = manager.GetBuffer<PathInformations>(carrier, true);
            if (results.Length > 1 || results.Length == 1 &&
                ((results[0].m_State & ~SimpleCompanionFlags) != 0 ||
                    results[0].m_Origin != Entity.Null || results[0].m_Destination != Entity.Null))
                return Slot.Foreign;
        }
        // The three commercial producers publish the pending result through
        // an EndFrameBarrier command buffer. Never write an absent or ready slot.
        if (!manager.HasComponent<PathInformation>(carrier) || !manager.HasBuffer<PathElement>(carrier))
            return Slot.Awaiting;
        var information = manager.GetComponentData<PathInformation>(carrier);
        if ((information.m_State & PathFlags.Pending) == 0)
            return Slot.Awaiting;
        return IsCommercialPlaceholder(information) ? Slot.Pending : Slot.Foreign;
    }

    private bool HasCommercialPlaceholder(Entity carrier) => manager.HasComponent<PathInformation>(carrier) &&
        IsCommercialPlaceholder(manager.GetComponentData<PathInformation>(carrier));

    private static bool IsCommercialPlaceholder(PathInformation information) =>
        information.m_State == PathFlags.Pending && information.m_Origin == Entity.Null &&
        information.m_Destination == Entity.Null && information.m_Distance == 0 &&
        information.m_Duration == 0 && information.m_TotalCost == 0 && information.m_Methods == 0;

    private bool IsDifferentLiveTrade(PathfindSetupSystem.SetupListItem item, SetupTargetType currentKind)
    {
        var target = item.m_Target;
        return target.m_Type != currentKind && NativeTradeGate.IsTradeTarget(target) &&
            ReadRequest(item.m_Owner, target.m_Type, target.m_Resource, out _, out int amount) && amount == target.m_Value;
    }

    private static PathInformation NoPath() => new() { m_Distance = -1f, m_Duration = -1f, m_TotalCost = -1f };

    private void FinishFailure(Search search) => Finish(search, NoPath(), copyPath: false);

    internal void Clear()
    {
        foreach (var search in searches)
            if (manager.Exists(search.ResultCarrier))
                manager.DestroyEntity(search.ResultCarrier);
        searches.Clear();
        activeCarriers.Clear();
        while (availableResults.Count != 0)
        {
            var entity = availableResults.Pop();
            if (manager.Exists(entity))
                manager.DestroyEntity(entity);
        }
        setupIndex.Clear();
        setupByOwner.Clear();
        BeginBatch();
    }

    private Entity GetResultCarrier()
    {
        if (availableResults.Count == 0)
        {
            using var created = manager.CreateEntity(resultArchetype, 16, Allocator.Temp);
            foreach (var result in created)
                availableResults.Push(result);
        }
        var entity = availableResults.Pop();
        manager.SetComponentData(entity, new PathInformation { m_State = PathFlags.Pending });
        return entity;
    }

    private void ReleaseOwner(Search search)
    {
        if (search.Carrier == Entity.Null)
            return;
        activeCarriers.Remove(search.Carrier);
        search.Carrier = Entity.Null;
    }

    private void Retire(int index)
    {
        var search = searches[index];
        manager.GetBuffer<PathElement>(search.ResultCarrier).Clear();
        availableResults.Push(search.ResultCarrier);
        ReleaseOwner(search);
        searches.RemoveAt(index);
    }

    private void Enqueue(Search search, uint frame)
    {
        var tier = search.RemainingTiers[search.NextTier++];
        int startCount = search.CandidateIsStart ? tier.Count : search.Opposite.Length;
        int endCount = search.CandidateIsStart ? search.Opposite.Length : tier.Count;
        var action = new PathfindAction(startCount, endCount, Allocator.Persistent,
            search.Parameters, search.OriginType, search.DestinationType);
        try
        {
            ref var data = ref action.data;
            for (int i = 0; i < tier.Count; i++)
            {
                if (search.CandidateIsStart)
                    data.m_StartTargets[i] = tier[i];
                else
                    data.m_EndTargets[i] = tier[i];
            }
            for (int i = 0; i < search.Opposite.Length; i++)
            {
                if (search.CandidateIsStart)
                    data.m_EndTargets[i] = search.Opposite[i];
                else
                    data.m_StartTargets[i] = search.Opposite[i];
            }
            manager.SetComponentData(search.ResultCarrier, new PathInformation { m_State = PathFlags.Pending });
            search.ResultFrame = frame;
            queue.Enqueue(action, search.ResultCarrier, default, frame, search.System, false);
        }
        catch
        {
            action.Dispose();
            throw;
        }
    }

    private void Finish(Search search, PathInformation result, bool copyPath)
    {
        var buffer = manager.GetBuffer<PathElement>(search.Carrier);
        if (copyPath)
            buffer.CopyFrom(manager.GetBuffer<PathElement>(search.ResultCarrier, true).AsNativeArray());
        else
            buffer.Clear();
        bool emptyPath = buffer.Length == 0;
        if (manager.HasComponent<PathOwner>(search.Carrier))
        {
            var owner = manager.GetComponentData<PathOwner>(search.Carrier);
            owner.m_State = (owner.m_State & ~PathFlags.Pending) | PathFlags.Updated;
            if (emptyPath)
                owner.m_State |= PathFlags.Failed;
            manager.SetComponentData(search.Carrier, owner);
        }
        if (manager.HasBuffer<PathInformations>(search.Carrier))
        {
            var results = manager.GetBuffer<PathInformations>(search.Carrier);
            var entry = new PathInformations
            {
                m_Origin = result.m_Origin,
                m_Destination = result.m_Destination,
                m_Distance = result.m_Distance,
                m_Duration = result.m_Duration,
                m_TotalCost = result.m_TotalCost,
                m_Methods = result.m_Methods
            };
            if (results.Length == 0)
                results.Add(entry);
            else
                results[0] = entry;
        }
        var previous = manager.GetComponentData<PathInformation>(search.Carrier);
        if (copyPath && search.Kind == SetupTargetType.StorageTransfer)
            BeforeStorageHandoff?.Invoke(search.Carrier,
                search.CandidateIsStart ? result.m_Origin : result.m_Destination, search.Goods, search.Amount);
        result.m_State = previous.m_State & ~PathFlags.Pending;
        manager.SetComponentData(search.Carrier, result);
    }

    private bool ReadRequest(Entity carrier, SetupTargetType kind, Resource goods, out Entity payer, out int amount)
    {
        payer = Entity.Null;
        amount = 0;
        if (manager.HasComponent<Deleted>(carrier) || manager.HasComponent<Destroyed>(carrier))
            return false;
        switch (kind)
        {
            case SetupTargetType.ResourceSeller when manager.HasComponent<ResourceBuyer>(carrier):
                var buyer = manager.GetComponentData<ResourceBuyer>(carrier);
                payer = buyer.m_Payer;
                amount = buyer.m_AmountNeeded;
                return buyer.m_ResourceNeeded == goods;
            case SetupTargetType.ResourceExport when manager.HasComponent<ResourceExporter>(carrier):
                var seller = manager.GetComponentData<ResourceExporter>(carrier);
                amount = seller.m_Amount;
                return seller.m_Resource == goods;
            case SetupTargetType.StorageTransfer when manager.HasComponent<StorageTransfer>(carrier):
                var transfer = manager.GetComponentData<StorageTransfer>(carrier);
                amount = transfer.m_Amount;
                return transfer.m_Resource == goods;
            default:
                return false;
        }
    }

    private static StartResult Unsupported(string category, string reason)
    {
        DiagnosticStages.Mark("RANKED_PATH_UNSUPPORTED_" + category, reason);
        return StartResult.Unsupported;
    }
}
