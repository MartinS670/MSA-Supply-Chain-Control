using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace MSA.StockTools;

public sealed partial class CityBookingClock : GameSystemBase, IDefaultSerializable
{
    private const int SaveVersion = 1;
    private const int MaximumPendingWindows = 3;
    internal static readonly Guid VerifiedGameModule = new("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d");

    private readonly CityBookingClockState state = new();
    private readonly Queue<Window> pending = new();
    private readonly Stack<Window> available = new();
    private readonly Dictionary<Entity, Dictionary<CityBookingClockKey, CityBookingClockState.Side>> observations = new();
    private StorageTransferSystem consumer = null!;
    private SimulationSystem simulation = null!;
    private EntityQuery bookings;
    private Window? starting;
    private uint previousVersion;
    private bool fullBefore;
    private bool loaded;
    private bool failed;
    private int pruneCounter;
    private int observationGeneration;

    protected override void OnCreate()
    {
        base.OnCreate();
        consumer = World.GetOrCreateSystemManaged<StorageTransferSystem>();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        bookings = GetEntityQuery(BookingsQuery());
    }

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        loaded = false;
        FinishPending();
        failed = false;
        fullBefore = true;
        previousVersion = 0;
        pruneCounter = 0;
        observationGeneration = 0;
        state.Reset();
        base.OnGamePreload(purpose, mode);
    }

    protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
    {
        base.OnGameLoadingComplete(purpose, mode);
        loaded = mode == GameMode.Game;
        fullBefore = true;
    }

    protected override void OnDestroy()
    {
        FinishPending();
        while (available.TryPop(out var window))
            window.Dispose();
        base.OnDestroy();
    }

    internal static EntityQueryDesc BookingsQuery() => new()
        {
            All = new[] { ComponentType.ReadOnly<StorageTransferRequest>() },
            None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>() }
        };

    public override int GetUpdateInterval(SystemUpdatePhase phase) => NativeConsumer.GetUpdateInterval(phase);
    public override int GetUpdateOffset(SystemUpdatePhase phase) => NativeConsumer.GetUpdateOffset(phase);
    private StorageTransferSystem NativeConsumer => consumer ??= World.GetOrCreateSystemManaged<StorageTransferSystem>();

    internal JobHandle Begin(CityBookingMoment moment, uint version, EntityQuery query, EntityTypeHandle entities,
        BufferTypeHandle<StorageTransferRequest> requests, JobHandle dependencies)
    {
        if (!loaded || failed)
            return dependencies;
        try
        {
            DrainFinished();
            if (starting != null)
                throw new InvalidOperationException("The preceding storage booking observation did not finish its observation step.");
            if (pending.Count >= MaximumPendingWindows)
            {
                // A skipped boundary makes timestamps for replacements uncertain.
                observationGeneration++;
                state.Reset();
                fullBefore = true;
                return dependencies;
            }
            if (!available.TryPop(out var window))
                window = new Window();
            window.Moment = moment;
            window.BeforeVersion = version;
            window.Generation = observationGeneration;
            starting = window;
            var read = new ReadBookings(entities, requests, window.Before.AsParallelWriter(), previousVersion, fullBefore);
            window.BeforeHandle = read.ScheduleParallel(query, dependencies);
            return window.BeforeHandle;
        }
        catch (Exception error)
        {
            Fail(error);
            return dependencies;
        }
    }

    protected override void OnUpdate()
    {
        if (!loaded || failed || starting is not { } window)
            return;
        try
        {
            if (window.Moment.Frame != simulation.frameIndex)
                throw new InvalidOperationException("The storage booking observations did not run in the same game step.");

            // The native consumer schedules a writer for StorageTransferRequest, and
            // publishes its dependency. This read sees the actual post-write buffers.
            var read = new ReadBookings(GetEntityTypeHandle(), GetBufferTypeHandle<StorageTransferRequest>(true),
                window.After.AsParallelWriter(), window.BeforeVersion, all: false);
            window.AfterHandle = read.ScheduleParallel(bookings, JobHandle.CombineDependencies(Dependency, window.BeforeHandle));
            Dependency = window.AfterHandle;
            starting = null;
            pending.Enqueue(window);
            previousVersion = GlobalSystemVersion;
            fullBefore = false;
            DrainFinished();
        }
        catch (Exception error) { Fail(error); }
    }

    internal CityBookingStamp? ReadStamp(Entity from, Entity to, Resource good, StorageTransferFlags mode) =>
        ReadStamp(new CityBookingClockKey(from, to, good, mode), null);

    internal CityBookingStamp? ReadStamp(Entity from, Entity to, Resource good, StorageTransferFlags mode,
        long outgoingKg, long incomingKg, int outgoingCount, int incomingCount) =>
        ReadStamp(new CityBookingClockKey(from, to, good, mode),
            new CityBookingClockBalance(outgoingKg, incomingKg, outgoingCount, incomingCount));

    private CityBookingStamp? ReadStamp(CityBookingClockKey key, CityBookingClockBalance? balance)
    {
        if (!loaded || failed)
            return null;
        try
        {
            DrainFinished();
            return pending.Count == 0 ? state.Read(key, simulation.frameIndex, balance) : null;
        }
        catch (Exception error)
        {
            Fail(error);
            return null;
        }
    }

    public void SetDefaults(Context context) => state.Reset();

    public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
    {
        if (!failed)
        {
            try
            {
                // Save is already a snapshot boundary. Finish only our pending reads
                // so their evidence is not lost if the save follows a booking closely.
                foreach (var window in pending)
                    window.AfterHandle.Complete();
                DrainFinished();
            }
            catch (Exception error) { Fail(error); }
        }
        var records = !failed && pending.Count == 0
            ? state.Receipts.Where(entry => EntityManager.Exists(entry.Key.From) && EntityManager.Exists(entry.Key.To)).ToArray()
            : Array.Empty<KeyValuePair<CityBookingClockKey, CityBookingClockReceipt>>();
        writer.Write(SaveVersion);
        writer.Write(records.Length);
        foreach (var entry in records)
        {
            var key = entry.Key;
            var (moment, balance) = entry.Value;
            // Native entity serialization remaps endpoints on load; never save raw indexes.
            writer.Write(key.From);
            writer.Write(key.To);
            writer.Write((ulong)key.Good);
            writer.Write((int)key.Mode);
            writer.Write(moment.Frame);
            writer.Write(moment.Year);
            writer.Write(moment.Month);
            writer.Write(moment.Minute);
            writer.Write(balance.OutgoingKg);
            writer.Write(balance.IncomingKg);
            writer.Write(balance.OutgoingCount);
            writer.Write(balance.IncomingCount);
        }
    }

    public void Deserialize<TReader>(TReader reader) where TReader : IReader
    {
        state.Reset();
        reader.Read(out int version);
        reader.Read(out int count);
        if (version != SaveVersion || count is < 0 or > 1_000_000)
            return;
        for (int i = 0; i < count; i++)
        {
            reader.Read(out Entity from);
            reader.Read(out Entity to);
            reader.Read(out ulong resource);
            reader.Read(out int mode);
            reader.Read(out uint frame);
            reader.Read(out int year);
            reader.Read(out int month);
            reader.Read(out int minute);
            reader.Read(out long outgoingKg);
            reader.Read(out long incomingKg);
            reader.Read(out int outgoingCount);
            reader.Read(out int incomingCount);
            var key = new CityBookingClockKey(from, to, (Resource)resource, (StorageTransferFlags)mode);
            var moment = new CityBookingMoment(frame, year, month, minute);
            var balance = new CityBookingClockBalance(outgoingKg, incomingKg, outgoingCount, incomingCount);
            if (from != Entity.Null && to != Entity.Null && from != to && CityBookingClockState.Supports(key.Good, key.Mode) &&
                moment.Valid && !balance.Empty && outgoingKg >= 0 && incomingKg >= 0 && outgoingCount >= 0 && incomingCount >= 0)
                state.Restore(key, new CityBookingClockReceipt(moment, balance));
        }
    }

    private void DrainFinished()
    {
        while (pending.TryPeek(out var window) && window.AfterHandle.IsCompleted)
        {
            window.AfterHandle.Complete();
            pending.Dequeue();
            try
            {
                if (window.Generation != observationGeneration)
                {
                    window.Before.Clear();
                    window.After.Clear();
                    continue;
                }
                Feed(window.Before, null);
                Feed(window.After, window.Moment);
                if (++pruneCounter == 64)
                {
                    state.Prune(EntityManager.Exists);
                    pruneCounter = 0;
                }
            }
            finally { available.Push(window); }
        }
    }

    private void Feed(NativeQueue<Observation> rows, CityBookingMoment? moment)
    {
        observations.Clear();
        while (rows.TryDequeue(out var row))
        {
            if (!observations.TryGetValue(row.Owner, out var owner))
                observations.Add(row.Owner, owner = new());
            if (row.Target == Entity.Null)
                continue;
            bool incoming = (row.Flags & StorageTransferFlags.Incoming) != 0;
            var key = new CityBookingClockKey(incoming ? row.Target : row.Owner, incoming ? row.Owner : row.Target,
                row.Good, row.Flags & ~StorageTransferFlags.Incoming);
            owner.TryGetValue(key, out var side);
            owner[key] = new CityBookingClockState.Side(side.Kg + row.Amount, side.Count + 1);
        }
        if (observations.Count != 0 || state.NeedsBaseline)
            state.Observe(observations, moment);
    }

    private void FinishPending()
    {
        if (starting is { } open)
        {
            open.BeforeHandle.Complete();
            open.AfterHandle.Complete();
            open.Before.Clear();
            open.After.Clear();
            available.Push(open);
            starting = null;
        }
        while (pending.TryDequeue(out var window))
        {
            window.AfterHandle.Complete();
            window.Before.Clear();
            window.After.Clear();
            available.Push(window);
        }
    }

    private void Fail(Exception error)
    {
        failed = true;
        state.DropUncertainTimes();
        Mod.Log.Warn($"Booking timestamps paused until the next city load: {error.Message}");
    }

    private sealed class Window : IDisposable
    {
        internal NativeQueue<Observation> Before = new(Allocator.Persistent);
        internal NativeQueue<Observation> After = new(Allocator.Persistent);
        internal JobHandle BeforeHandle;
        internal JobHandle AfterHandle;
        internal CityBookingMoment Moment;
        internal uint BeforeVersion;
        internal int Generation;

        public void Dispose()
        {
            Before.Dispose();
            After.Dispose();
        }
    }

    private readonly record struct Observation(Entity Owner, Entity Target, Resource Good, StorageTransferFlags Flags, int Amount);

    private struct ReadBookings(EntityTypeHandle entities, BufferTypeHandle<StorageTransferRequest> bookings,
        NativeQueue<Observation>.ParallelWriter output, uint version, bool all) : IJobChunk
    {
        [ReadOnly] private EntityTypeHandle entityType = entities;
        [ReadOnly] private BufferTypeHandle<StorageTransferRequest> bookingType = bookings;
        private NativeQueue<Observation>.ParallelWriter rows = output;
        private readonly uint changedSince = version;
        private readonly bool fullSnapshot = all;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            if (!fullSnapshot && !chunk.DidChange(ref bookingType, changedSince))
                return;
            var owners = chunk.GetNativeArray(entityType);
            var buffers = chunk.GetBufferAccessor(ref bookingType);
            var indices = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
            while (indices.NextEntityIndex(out int index))
            {
                var owner = owners[index];
                rows.Enqueue(new Observation(owner, Entity.Null, default, default, 0));
                var buffer = buffers[index];
                foreach (var booking in buffer)
                {
                    if (booking.m_Target == Entity.Null || booking.m_Target == owner || booking.m_Amount <= 0 ||
                        !CityBookingClockState.Supports(booking.m_Resource, booking.m_Flags & ~StorageTransferFlags.Incoming))
                        continue;
                    rows.Enqueue(new Observation(owner, booking.m_Target, booking.m_Resource, booking.m_Flags, booking.m_Amount));
                }
            }
        }
    }
}

public sealed partial class CityBookingClockBefore : GameSystemBase
{
    private StorageTransferSystem consumer = null!;
    private SimulationSystem simulation = null!;
    private TimeSystem time = null!;
    private CityBookingClock clock = null!;
    private EntityQuery bookings;
    private EntityQuery timeSettings;
    private EntityQuery timeData;

    protected override void OnCreate()
    {
        base.OnCreate();
        consumer = World.GetOrCreateSystemManaged<StorageTransferSystem>();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        time = World.GetOrCreateSystemManaged<TimeSystem>();
        clock = World.GetOrCreateSystemManaged<CityBookingClock>();
        bookings = GetEntityQuery(CityBookingClock.BookingsQuery());
        timeSettings = GetEntityQuery(ComponentType.ReadOnly<TimeSettingsData>());
        timeData = GetEntityQuery(ComponentType.ReadOnly<TimeData>());
        RequireForUpdate(timeSettings);
        RequireForUpdate(timeData);
    }

    public override int GetUpdateInterval(SystemUpdatePhase phase) => NativeConsumer.GetUpdateInterval(phase);
    public override int GetUpdateOffset(SystemUpdatePhase phase) => NativeConsumer.GetUpdateOffset(phase);
    private StorageTransferSystem NativeConsumer => consumer ??= World.GetOrCreateSystemManaged<StorageTransferSystem>();

    protected override void OnUpdate()
    {
        if (!timeSettings.TryGetSingleton<TimeSettingsData>(out var settings) || settings.m_DaysPerYear <= 0 ||
            !timeData.TryGetSingleton<TimeData>(out var data))
            return;
        uint frame = simulation.frameIndex;
        double relativeFrame = unchecked(frame - data.m_FirstFrame);
        var stamp = CityBookingMoment.FromGameClock(frame, time.GetYear(settings, data, relativeFrame),
            time.GetTimeOfYear(settings, data, relativeFrame), time.GetTimeOfDay(settings, data, relativeFrame));
        if (stamp is not { } moment)
            return;
        Dependency = clock.Begin(moment, GlobalSystemVersion, bookings, GetEntityTypeHandle(),
            GetBufferTypeHandle<StorageTransferRequest>(true), Dependency);
    }
}
