using System;
using System.Collections.Generic;
using Purpose = Colossal.Serialization.Entities.Purpose;
using Game;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace Cargo3.Briar;

public static class NativeCompanyTripTrace
{
    public static Action<uint, Entity, Entity, Resource> Request { get; set; }

    internal static void Report(uint frame, Entity carrier, Entity buyer, Resource goods)
    {
        if (Request is not { } observer)
            return;
        try { observer(frame, carrier, buyer, goods); }
        catch (Exception error)
        {
            Request = null;
            Mod.Log.Warn($"Cargo 3 company trip observer stopped: {error.Message}");
        }
    }
}

/// <summary>Bounded, read-only observation of requests submitted to native pathfinding.</summary>
public sealed partial class NativeRouteOutcomeSystem : GameSystemBase
{
    private const int Capacity = 1024;
    private const int MaxPerUpdate = 96;
    private const uint MaxAgeFrames = 1024;

    private static NativeRouteOutcomeSystem active;

    private readonly Dictionary<Entity, Attempt> tracked = new();
    private readonly Queue<Attempt> waiting = new();
    private NativeArray<Attempt> input;
    private NativeArray<Observation> output;
    private JobHandle probe;
    private SimulationSystem simulation;
    private int probing;
    private uint observedFrame;
    private ulong nextAttempt;
    private bool faulted;

    private struct Attempt
    {
        public uint Frame;
        public ulong Sequence;
        public Entity Carrier;
        public Entity Requester;
        public Resource Goods;
        public int Kilograms;
        public bool Buying;
        public bool ObservedPending;
        public SetupTargetType Kind;

        public bool SameSearch(Attempt other) => Frame == other.Frame && Carrier == other.Carrier &&
            Requester == other.Requester && Goods == other.Goods && Kilograms == other.Kilograms &&
            Buying == other.Buying && Kind == other.Kind;
    }

    private enum State : byte
    {
        NotVisible,
        Pending,
        RouteFound,
        NoRoute,
        Unobserved
    }

    private struct Observation
    {
        public State State;
        public Entity Partner;
    }

    protected override void OnCreate()
    {
        base.OnCreate();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        active = this;
    }

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        Clear();
        faulted = false;
        base.OnGamePreload(purpose, mode);
    }

    protected override void OnDestroy()
    {
        Clear();
        if (input.IsCreated)
            input.Dispose();
        if (output.IsCreated)
            output.Dispose();
        if (ReferenceEquals(active, this))
            active = null;
        base.OnDestroy();
    }

    private void Clear()
    {
        if (probing != 0)
            probe.Complete();
        probing = 0;
        nextAttempt = 0;
        tracked.Clear();
        waiting.Clear();
    }

    internal static void Track(uint frame, Entity carrier, Entity requester, Resource goods,
        int kilograms, bool buying, SetupTargetType kind)
    {
        if (NativeTradeTrace.RouteOutcome == null || active == null || active.faulted)
            return;

        var attempt = new Attempt
        {
            Frame = frame, Carrier = carrier, Requester = requester,
            Goods = goods, Kilograms = kilograms, Buying = buying, Kind = kind
        };

        try
        {
            if (carrier == Entity.Null)
            {
                Emit(frame, attempt, Entity.Null, "search_ended_unobserved");
                return;
            }
            if (active.tracked.TryGetValue(carrier, out var previous))
            {
                if (attempt.SameSearch(previous))
                    return;

                // Native results identify a carrier rather than a trade order.
                // A second search on the same carrier makes both results ambiguous.
                active.tracked.Remove(carrier);
                Emit(frame, previous, Entity.Null, "overlapping_search_unobserved");
                Emit(frame, attempt, Entity.Null, "overlapping_search_unobserved");
                return;
            }
            if (active.tracked.Count >= Capacity || active.waiting.Count >= Capacity)
            {
                Emit(frame, attempt, Entity.Null, "tracking_capacity");
                return;
            }

            attempt.Sequence = ++active.nextAttempt;
            active.tracked.Add(carrier, attempt);
            active.waiting.Enqueue(attempt);
            if (kind == SetupTargetType.ResourceSeller && buying && requester != Entity.Null)
                NativeCompanyTripTrace.Report(frame, carrier, requester, goods);
        }
        catch (Exception error)
        {
            active.DisableObservation(error);
        }
    }

    internal static void RecordNoEligible(uint frame, Entity carrier, Entity requester,
        Resource goods, int kilograms, bool buying, SetupTargetType kind, string reason, int nativeCandidates)
    {
        if (NativeTradeTrace.RouteOutcome == null || active == null || active.faulted)
            return;

        if (active.tracked.TryGetValue(carrier, out var previous))
        {
            active.tracked.Remove(carrier);
            Emit(frame, previous, Entity.Null, "overlapping_search_unobserved");
        }

        Emit(frame, new Attempt
        {
            Frame = frame, Carrier = carrier, Requester = requester,
            Goods = goods, Kilograms = kilograms, Buying = buying, Kind = kind
        },
            Entity.Null, "no_eligible_candidate", reason, nativeCandidates);
    }

    protected override void OnUpdate()
    {
        if (NativeTradeTrace.RouteOutcome == null || faulted)
            return;

        try
        {
            if (probing != 0)
            {
                // Never block the main thread on a gameplay job to take a sample.
                if (!probe.IsCompleted)
                    return;
                probe.Complete();
                Consume();
            }
            if (waiting.Count != 0)
                Schedule(simulation.frameIndex);
        }
        catch (Exception error)
        {
            DisableObservation(error);
        }
    }

    private void Schedule(uint frame)
    {
        if (!input.IsCreated)
            input = new NativeArray<Attempt>(MaxPerUpdate, Allocator.Persistent);
        if (!output.IsCreated)
            output = new NativeArray<Observation>(MaxPerUpdate, Allocator.Persistent);

        int taken = 0;
        while (waiting.Count != 0 && taken < MaxPerUpdate)
        {
            var item = waiting.Dequeue();
            if (!IsTracked(item))
                continue;
            if (unchecked(frame - item.Frame) >= MaxAgeFrames)
            {
                End(item, frame, Entity.Null, "search_ended_unobserved");
                continue;
            }
            input[taken++] = item;
        }
        if (taken == 0)
            return;

        var job = new ReadPathJob
        {
            Count = taken, Attempts = input, Observations = output,
            Paths = GetComponentLookup<PathInformation>(true),
            Buyers = GetComponentLookup<ResourceBuyer>(true),
            Exporters = GetComponentLookup<ResourceExporter>(true),
            Transfers = GetComponentLookup<StorageTransfer>(true)
        };
        probe = job.Schedule(Dependency);
        Dependency = probe;
        observedFrame = frame;
        probing = taken;
    }

    private void Consume()
    {
        int count = probing;
        probing = 0;
        for (int index = 0; index < count; index++)
        {
            var item = input[index];
            if (!IsTracked(item))
                continue;
            var observation = output[index];
            switch (observation.State)
            {
                case State.RouteFound:
                    End(item, observedFrame, observation.Partner, "route_found");
                    break;
                case State.NoRoute:
                    End(item, observedFrame, Entity.Null, "no_route");
                    break;
                case State.Unobserved:
                    End(item, observedFrame, Entity.Null, "search_ended_unobserved");
                    break;
                case State.Pending:
                    item.ObservedPending = true;
                    tracked[item.Carrier] = item;
                    waiting.Enqueue(item);
                    break;
                default:
                    // The command buffer may not have exposed the request yet.
                    // A previously seen pending request disappearing is ambiguous.
                    if (item.ObservedPending || unchecked(observedFrame - item.Frame) >= 32)
                        End(item, observedFrame, Entity.Null, "search_ended_unobserved");
                    else
                        waiting.Enqueue(item);
                    break;
            }
        }
    }

    private bool IsTracked(Attempt item) => tracked.TryGetValue(item.Carrier, out var current) && item.Sequence == current.Sequence;

    private void End(Attempt attempt, uint frame, Entity partner, string outcome)
    {
        tracked.Remove(attempt.Carrier);
        Emit(frame, attempt, partner, outcome);
    }

    private static void Emit(uint frame, Attempt attempt, Entity partner, string outcome,
        string reason = null, int nativeCandidates = 0)
    {
        var observer = NativeTradeTrace.RouteOutcome;
        if (observer == null)
            return;
        try
        {
            string value = FormattableString.Invariant($"{outcome}|{(attempt.Buying ? "buy" : "sell")}|{attempt.Frame}");
            if (reason != null)
                value += FormattableString.Invariant($"|{reason}|{nativeCandidates}");
            observer(frame, attempt.Requester, partner, attempt.Goods, attempt.Kilograms, value);
        }
        catch (Exception error)
        {
            NativeTradeTrace.RouteOutcome = null;
            Mod.Log.Warn($"Cargo 3 route outcome observer stopped: {error.Message}");
        }
    }

    private void DisableObservation(Exception error)
    {
        faulted = true;
        DiagnosticStages.Mark("TRADE_ROUTE_OBSERVER_FAULT", $"{error.GetType().Name}: {error.Message}");
        Mod.Log.Warn($"Cargo 3 route outcome sampling stopped until the next load: {error}");
    }

    private struct ReadPathJob : IJob
    {
        public int Count;
        [ReadOnly] public NativeArray<Attempt> Attempts;
        [WriteOnly] public NativeArray<Observation> Observations;
        [ReadOnly] public ComponentLookup<PathInformation> Paths;
        [ReadOnly] public ComponentLookup<ResourceBuyer> Buyers;
        [ReadOnly] public ComponentLookup<ResourceExporter> Exporters;
        [ReadOnly] public ComponentLookup<StorageTransfer> Transfers;

        public void Execute()
        {
            for (int i = 0; i < Count; i++)
            {
                var attempt = Attempts[i];
                Observations[i] = Inspect(attempt);
            }
        }

        private Observation Inspect(Attempt attempt)
        {
            if (!MatchesTrade(attempt) || !Paths.TryGetComponent(attempt.Carrier, out var path))
                return default;
            return ClassifyPath(attempt, path);
        }

        private static Observation ClassifyPath(Attempt attempt, PathInformation path)
        {
            if ((path.m_State & PathFlags.Pending) != 0)
                return new Observation { State = State.Pending };
            if ((path.m_State & (PathFlags.Obsolete | PathFlags.CachedObsolete)) != 0)
                return new Observation { State = State.Unobserved };

            // A business buy finds a seller as its route destination. The native
            // signed storage buy is the only monitored request whose source is
            // the route origin. A route endpoint is never treated as a booking.
            var partner = attempt.Kind == SetupTargetType.StorageTransfer && attempt.Buying
                ? path.m_Origin : path.m_Destination;
            // An ordinary commercial PathInformation result clears Pending and
            // copies the native result, without copying PathOwner's Failed bit.
            // Native pathfinding initializes an unsuccessful result with null
            // endpoints and a negative distance; a skipped successful path is 0.
            if ((path.m_State & PathFlags.Failed) != 0 ||
                (path.m_Origin == Entity.Null && path.m_Destination == Entity.Null && path.m_Distance < 0f))
                return new Observation { State = State.NoRoute };
            return partner != Entity.Null && partner != attempt.Requester
                ? new Observation { State = State.RouteFound, Partner = partner }
                : new Observation { State = State.Unobserved };
        }

        private bool MatchesTrade(Attempt attempt) => attempt.Kind switch
        {
            SetupTargetType.ResourceSeller => Buyers.TryGetComponent(attempt.Carrier, out var buyer) &&
                buyer.m_ResourceNeeded == attempt.Goods &&
                (buyer.m_Payer == Entity.Null || buyer.m_Payer == attempt.Requester),
            SetupTargetType.ResourceExport => Exporters.TryGetComponent(attempt.Carrier, out var seller) && seller.m_Resource == attempt.Goods,
            SetupTargetType.StorageTransfer => Transfers.TryGetComponent(attempt.Carrier, out var transfer) &&
                transfer.m_Resource == attempt.Goods && (transfer.m_Amount < 0) == attempt.Buying,
            _ => false
        };
    }
}
