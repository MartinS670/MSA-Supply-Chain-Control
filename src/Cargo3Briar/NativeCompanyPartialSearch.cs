using System;
using System.Collections.Generic;
using System.Reflection;
using Game.Buildings;
using Game.Citizens;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Pathfind;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Item = Game.Simulation.PathfindSetupSystem.SetupListItem;

namespace Cargo3.Briar;

// Reuse the game's native seller discovery and lane constraints. The smallest
// search amount is a probe only and never changes the economic request.
internal sealed class NativeCompanyPartialSearch(PathfindSetupSystem setup, BookingBudget budget)
{
    private const int MaxProbesPerBatch = 16;
    private const uint BatchInterval = 32;
    private const uint EmptyProbeInterval = 512;
    private const int ProbeAmount = 1;
    private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly FieldInfo Seeker = typeof(PathfindSetupSystem).GetField("m_TargetSeekerData", InstancePrivate);
    private static readonly FieldInfo ResourceSetup = typeof(PathfindSetupSystem).GetField("m_ResourcePathfindSetup", InstancePrivate);
    private static readonly PropertyInfo SetupDependency = typeof(PathfindSetupSystem).GetProperty("Dependency", InstancePrivate);
    internal static bool Verified => GameCompatibility.Verified &&
        Seeker?.FieldType == typeof(PathfindTargetSeekerData) && ResourceSetup?.FieldType == typeof(ResourcePathfindSetup) &&
        SetupDependency?.PropertyType == typeof(JobHandle);

    private readonly List<Probe> pending = new(MaxProbesPerBatch);
    private readonly HashSet<Entity> carriers = new();
    private readonly Dictionary<int, TradeCounterpartyPolicies> candidatePolicies = new();
    private readonly Dictionary<(Entity Owner, Resource Goods), EmptyProbe> lastEmpty = new();
    private readonly Queue<((Entity Owner, Resource Goods) Key, uint Frame)> retireEmpty = new();
    private uint frame, lastBatch;
    private bool hasRun;
    internal readonly struct Probe(int index, Entity owner, int originalCandidates)
    {
        internal readonly int Index = index;
        internal readonly Entity Owner = owner;
        internal readonly int OriginalCandidates = originalCandidates;
    }

    private readonly record struct EmptyProbe(uint Observed, (int Policy, int Options) Version,
        BriarRuntime.TradePolicyStamp Owner, TradeCounterpartyPolicies Candidates);

    internal IReadOnlyList<Probe> Pending => pending;

    internal void BeginBatch(uint currentFrame)
    {
        pending.Clear();
        carriers.Clear();
        candidatePolicies.Clear();
        frame = currentFrame;
        while (retireEmpty.Count != 0 && unchecked(frame - retireEmpty.Peek().Frame) >= EmptyProbeInterval)
        {
            var expired = retireEmpty.Dequeue();
            if (lastEmpty.TryGetValue(expired.Key, out var stamp) && stamp.Observed == expired.Frame)
                lastEmpty.Remove(expired.Key);
        }
    }

    internal void Reset()
    {
        BeginBatch(0);
        lastEmpty.Clear();
        retireEmpty.Clear();
        hasRun = false;
    }

    internal void ObserveResult(Probe probe, Resource goods, bool hasEligiblePath)
    {
        if (hasEligiblePath)
            return;
        var key = (probe.Owner, goods);
        var owner = BriarRuntime.CaptureTradePolicy(BriarRuntime.Property(probe.Owner), goods, buy: true);
        candidatePolicies.TryGetValue(probe.Index, out var candidates);
        if (lastEmpty.TryAdd(key, new EmptyProbe(frame, BriarRuntime.TradePolicyVersion, owner, candidates)))
            retireEmpty.Enqueue((key, frame));
    }

    internal bool Enqueue(int index, Item item, Entity owner, int originalCandidates)
    {
        if (pending.Count == MaxProbesPerBatch || item.m_Target.m_Value <= ProbeAmount ||
            item.m_Target.m_Type != SetupTargetType.ResourceSeller || item.m_ActionStart ||
            (item.m_Parameters.m_PathfindFlags & (PathfindFlags.MultipleOrigins | PathfindFlags.MultipleDestinations)) != 0 ||
            !budget.IsPhysical(item.m_Target.m_Resource) ||
            StillEmpty(owner, item.m_Target.m_Resource, out bool policyChanged) ||
            !policyChanged && hasRun && unchecked(frame - lastBatch) < BatchInterval)
            return false;

        var manager = setup.EntityManager;
        if (!manager.HasComponent<ResourceBuyer>(item.m_Owner) || !manager.HasComponent<BuyingCompany>(owner) ||
            !manager.HasBuffer<TripNeeded>(item.m_Owner) || manager.HasComponent<Household>(owner))
            return false;
        var order = manager.GetComponentData<ResourceBuyer>(item.m_Owner);
        if (order.m_AmountNeeded != item.m_Target.m_Value || order.m_ResourceNeeded != item.m_Target.m_Resource ||
            (order.m_Payer == Entity.Null ? item.m_Owner : order.m_Payer) != owner || !carriers.Add(item.m_Owner))
            return false;
        pending.Add(new Probe(index, owner, originalCandidates));
        return true;
    }

    private bool StillEmpty(Entity owner, Resource goods, out bool policyChanged)
    {
        policyChanged = false;
        var key = (owner, goods);
        if (!lastEmpty.TryGetValue(key, out var probe))
            return false;
        var version = BriarRuntime.TradePolicyVersion;
        if (probe.Version == version)
            return true;
        if (probe.Owner.Equals(BriarRuntime.CaptureTradePolicy(BriarRuntime.Property(owner), goods, buy: true)) &&
            probe.Candidates?.IsCurrent() != false)
        {
            lastEmpty[key] = probe with { Version = version };
            return true;
        }
        lastEmpty.Remove(key);
        policyChanged = true;
        return false;
    }

    internal void Discover(NativeList<Item> items, Func<Probe, Entity, bool> permits)
    {
        if (pending.Count == 0)
            return;
        hasRun = true;
        lastBatch = frame;
        using var rows = new NativeList<Item>(pending.Count, Allocator.TempJob);
        using var targets = new NativeQueue<PathfindSetupTarget>(Allocator.TempJob);
        foreach (var request in pending)
        {
            var probe = items[request.Index];
            probe.m_Target.m_Value = ProbeAmount;
            probe.m_Buffer = default;
            rows.Add(probe);
        }

        var native = (ResourcePathfindSetup)ResourceSetup.GetValue(setup);
        var data = new PathfindSetupSystem.SetupData(0, rows.Length, rows,
            (PathfindTargetSeekerData)Seeker.GetValue(setup), targets.AsParallelWriter());
        native.SetupResourceSeller(setup, data, (JobHandle)SetupDependency.GetValue(setup)).Complete();

        // A seller may have several lane anchors. Evaluate the economic pair
        // once and keep all the native anchors for the usual route calculation.
        var allowed = new Dictionary<(int Request, Entity Seller), int>();
        while (targets.TryDequeue(out var target))
        {
            if ((uint)target.m_SetupIndex >= (uint)pending.Count || target.m_PathTarget.m_Target == Entity.Null)
                continue;
            var request = pending[target.m_SetupIndex];
            var item = items[request.Index];
            var seller = target.m_PathTarget.m_Target;
            var goods = item.m_Target.m_Resource;
            var key = (target.m_SetupIndex, seller);
            if (!allowed.TryGetValue(key, out int limit))
            {
                var manager = setup.EntityManager;
                limit = 0;
                if (seller != request.Owner && !manager.HasComponent<OutsideConnection>(seller) &&
                    manager.HasComponent<PropertyRenter>(seller))
                {
                    if (!candidatePolicies.TryGetValue(request.Index, out var candidates))
                        candidatePolicies.Add(request.Index, candidates = new TradeCounterpartyPolicies(goods, ownerBuys: true));
                    candidates.Add(BriarRuntime.Property(seller));
                    if (permits(request, seller))
                        limit = budget.Limit(seller, request.Owner, goods, item.m_Target.m_Value,
                            stage: false, initiatorBuys: true, out _, requirePhysicalBudget: true, requireBuyerCapacity: true);
                }
                allowed.Add(key, limit);
            }
            if (limit <= 0 || limit >= item.m_Target.m_Value)
                continue;

            var lane = target.m_PathTarget;
            lane.m_Cost += 100f * (1f - limit / (float)item.m_Target.m_Value);
            item.m_Buffer.Add(lane);
            items[request.Index] = item;
        }
    }
}
