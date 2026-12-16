using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Unity.Entities;

namespace Cargo3.Briar;

// Restores only missing increments on the exact legs of accepted native events.
// Cargo2 repaired the existing-row copy after its native booking. Keep the
// game's actual checkout and its costs, and restore only the kg it did not write.
internal sealed partial class StoragePairedCheckout
{
    internal const int MaxEvents = 256;
    private const int MaxRowCount = 4096;
    private readonly EntityManager manager;
    private readonly Dictionary<Entity, Candidate> candidates = new();
    private readonly HashSet<LegKey> proposed = new();
    private readonly HashSet<Entity> nativeSources = new();
    private readonly Dictionary<LegKey, Addition> accepted = new();
    private readonly HashSet<LegKey> competing = new();
    private readonly List<PreparedLeg> prepared = new();
    private readonly List<NativeFreeStorageRules.Leg<Entity>> decoded = new();
    private Resource watched, uncertain;
    private uint frame;
    private bool disabled, batchSkipped, needsObservation, reportedSkip, reportedFix;

    internal StoragePairedCheckout(EntityManager manager, StorageTransferSystem consumer) =>
        (this.manager, Consumer) = (manager, consumer);

    internal StorageTransferSystem Consumer { get; }
    internal bool Pending => candidates.Count > 0 || HasWitnesses;

    private readonly struct Candidate
    {
        internal readonly PathInformation Path;
        internal readonly Resource Goods;
        internal readonly int SignedKg;

        internal Candidate(PathInformation path, Resource goods, int signedKg) =>
            (Path, Goods, SignedKg) = (path, goods, signedKg);
    }

    private readonly record struct LegKey(Entity From, Entity To, Resource Goods, StorageTransferFlags Flags);
    private readonly record struct Addition(int First, int Total);
    private readonly record struct RowSnapshot(int Index, StorageTransferRequest Row);
    private readonly record struct PreparedLeg(LegKey Key, Addition Amount, RowSnapshot Out, RowSnapshot In);

    internal void Track(Entity carrier, PathInformation path, Resource goods, int signedKg, int requestedKg,
        uint requestFrame)
    {
        if (disabled || batchSkipped || !NativeStoragePairHook.Ready ||
            !NativeFreeStorageRules.OwnerMatches(carrier, path.m_Origin, path.m_Destination, signedKg) ||
            !NativeFreeStoragePath.IsFreeStorage(manager, path.m_Origin) ||
            !NativeFreeStoragePath.IsFreeStorage(manager, path.m_Destination))
            return;
        if (NativeStorageTransactionTrace.IsSelected(carrier, path.m_Origin, path.m_Destination, goods))
            AddWitness(carrier, path, goods, signedKg, requestedKg, requestFrame);
        if (!manager.HasBuffer<PathElement>(carrier) ||
            !NativeFreeStoragePath.TryReadLegs(manager, path, manager.GetBuffer<PathElement>(carrier, true), decoded, out _))
            return;
        if (candidates.Count >= MaxEvents)
        {
            Skipped("managed_batch_limit");
            Clear(keepWitnesses: true);
            batchSkipped = true;
            return;
        }
        if (!candidates.TryAdd(carrier, new Candidate(path, goods, signedKg)))
            return;
        watched |= goods;
        // A single completely new pair is appended correctly by the game. Only
        // wait on the producer when an exact side may be stale or admitted
        // checkouts could share a leg in this same update.
        if (needsObservation)
            return;
        foreach (var section in decoded)
        {
            var flags = (StorageTransferFlags)section.Flags;
            if (!proposed.Add(new LegKey(section.From, section.To, goods, flags)) ||
                TryRead(section.From, section.To, goods, flags, out var outgoing) && outgoing.Index >= 0 ||
                TryRead(section.To, section.From, goods, flags | StorageTransferFlags.Incoming, out var incoming) && incoming.Index >= 0)
            {
                needsObservation = true;
                break;
            }
        }
    }

    internal void Arm(uint currentFrame)
    {
        if (!disabled && (needsObservation || HasWitnesses) && Pending)
        {
            frame = currentFrame;
            NativeStoragePairHook.Arm(this);
        }
        else
            Clear();
    }

    internal void Observe(Entity carrier, Entity partner, Resource goods, int signedKg)
    {
        ObserveWitness(carrier, partner, goods, signedKg);
        if ((watched & goods) == 0 || (uncertain & goods) != 0)
            return;
        bool owned = candidates.TryGetValue(carrier, out var candidate);
        if (signedKg == 0 || signedKg == int.MinValue || !nativeSources.Add(carrier) ||
            !manager.Exists(carrier) || !manager.HasComponent<PathInformation>(carrier) ||
            !manager.HasBuffer<PathElement>(carrier))
        {
            uncertain |= goods;
            return;
        }

        var path = manager.GetComponentData<PathInformation>(carrier);
        Entity pathPartner = signedKg < 0 ? path.m_Origin : path.m_Destination;
        if (partner != pathPartner || !NativeFreeStorageRules.OwnerMatches(carrier, path.m_Origin, path.m_Destination, signedKg) ||
            owned && (candidate.Goods != goods || Math.Sign(candidate.SignedKg) != Math.Sign(signedKg) ||
                Math.Abs(signedKg) > Math.Abs(candidate.SignedKg) || !SamePath(path, candidate.Path)) ||
            !NativeFreeStoragePath.TryReadLegs(manager, path, manager.GetBuffer<PathElement>(carrier, true), decoded, out _))
        {
            // An unidentifiable event can have used any leg for this resource.
            uncertain |= goods;
            return;
        }

        int kg = Math.Abs(signedKg);
        foreach (var section in decoded)
        {
            var leg = new LegKey(section.From, section.To, goods, (StorageTransferFlags)section.Flags);
            if (!owned)
                competing.Add(leg);
            else if (!Active(leg.From) || !Active(leg.To))
                uncertain |= goods;
            else if (accepted.TryGetValue(leg, out var old))
            {
                if (!NativeFreeStorageRules.TryAddVolume(old.Total, kg, out var sum))
                    uncertain |= goods;
                else
                    accepted[leg] = new Addition(old.First, sum);
            }
            else
                accepted.Add(leg, new Addition(kg, kg));
        }
    }

    internal void Prepare()
    {
        // A selected witness may open the native queue for a brand new pair.
        // Keep the repair decision identical to an unobserved checkout.
        if (!needsObservation)
            return;
        foreach (var entry in accepted)
        {
            var leg = entry.Key;
            if (competing.Contains(leg) || !TryRead(leg.From, leg.To, leg.Goods, leg.Flags, out var outgoing) ||
                !TryRead(leg.To, leg.From, leg.Goods, leg.Flags | StorageTransferFlags.Incoming, out var incoming) ||
                !NativeFreeStorageRules.TryAddVolume(outgoing.Row.m_Amount, entry.Value.Total, out _) ||
                !NativeFreeStorageRules.TryAddVolume(incoming.Row.m_Amount, entry.Value.Total, out _))
            {
                uncertain |= leg.Goods;
                continue;
            }
            prepared.Add(new PreparedLeg(leg, entry.Value, outgoing, incoming));
        }
        if (uncertain != Resource.NoResource)
            Skipped("unresolved_or_overlapping_native_route");
    }

    internal void Complete(uint currentFrame)
    {
        try
        {
            if (disabled || frame != currentFrame)
                return;
            CaptureWitnessNativeBalances();
            if (prepared.Count == 0)
                return;

            var changes = new Dictionary<Resource, Dictionary<Entity, NativeFreeStorageRules.BufferEdit<StorageTransferRequest>>>();
            foreach (var booking in prepared)
            {
                var leg = booking.Key;
                if ((uncertain & leg.Goods) != 0)
                    continue;
                if (!CheckRow(booking, incoming: false, changes) || !CheckRow(booking, incoming: true, changes))
                {
                    uncertain |= leg.Goods;
                    Skipped("unexpected_native_balance");
                }
            }

            foreach (var entry in changes)
            {
                if ((uncertain & entry.Key) != 0 || entry.Value.Count == 0)
                    continue;
                NativeFreeStorageRules.Commit(entry.Value,
                    actor => new BookingRows(manager.GetBuffer<StorageTransferRequest>(actor)), SameKey,
                    (a, b) => SameKey(a, b) && a.m_Amount == b.m_Amount);
                if (!reportedFix)
                {
                    reportedFix = true;
                    DiagnosticStages.Mark("STORAGE_PAIR_REPAIRED", $"frame={currentFrame} goods={entry.Key}");
                }
            }
        }
        catch (Exception error) { Abort(error); }
        finally
        {
            PublishWitnesses(frame == currentFrame ? null : "native_frame_changed");
            Clear();
        }
    }

    private bool CheckRow(PreparedLeg booking, bool incoming,
        Dictionary<Resource, Dictionary<Entity, NativeFreeStorageRules.BufferEdit<StorageTransferRequest>>> changes)
    {
        var leg = booking.Key;
        Entity actor = incoming ? leg.To : leg.From;
        Entity partner = incoming ? leg.From : leg.To;
        var flags = incoming ? leg.Flags | StorageTransferFlags.Incoming : leg.Flags;
        var original = incoming ? booking.In : booking.Out;
        if (!TryRead(actor, partner, leg.Goods, flags, out var observed) || observed.Index < 0 ||
            !NativeStoragePairDelta.TryResolve(original.Index >= 0, original.Row.m_Amount, observed.Row.m_Amount,
                booking.Amount.First, booking.Amount.Total, out int wanted))
            return false;
        if (observed.Row.m_Amount == wanted)
            return true;

        if (!changes.TryGetValue(leg.Goods, out var perGood))
            changes.Add(leg.Goods, perGood = new());
        if (!perGood.TryGetValue(actor, out var edit))
            perGood.Add(actor, edit = new(manager.GetBuffer<StorageTransferRequest>(actor, true).Length));
        var next = observed.Row;
        next.m_Amount = wanted;
        edit.Rows.Add(new NativeFreeStorageRules.RowEdit<StorageTransferRequest>(observed.Index, observed.Row, next));
        return true;
    }

    private bool TryRead(Entity actor, Entity target, Resource goods, StorageTransferFlags flags, out RowSnapshot snapshot)
    {
        snapshot = new RowSnapshot(-1, default);
        if (!manager.Exists(actor) || !manager.HasBuffer<StorageTransferRequest>(actor))
            return false;
        var requests = manager.GetBuffer<StorageTransferRequest>(actor, true);
        int length = requests.Length;
        if (length > MaxRowCount)
            return false;
        for (int i = 0; i < length; i++)
        {
            var row = requests[i];
            if (row.m_Target != target || row.m_Resource != goods || row.m_Flags != flags)
                continue;
            if (snapshot.Index >= 0 || row.m_Amount < 0)
                return false;
            snapshot = new RowSnapshot(i, row);
        }
        return true;
    }

    private bool Active(Entity actor) => UiActors.Exists(manager, actor) &&
        (!manager.HasComponent<Building>(actor) ||
            !BuildingUtils.CheckOption(manager.GetComponentData<Building>(actor), BuildingOption.Inactive));

    private static bool SamePath(PathInformation a, PathInformation b) => a.m_Origin == b.m_Origin &&
        a.m_Destination == b.m_Destination && a.m_Distance == b.m_Distance && a.m_State == b.m_State;

    private static bool SameKey(StorageTransferRequest a, StorageTransferRequest b) =>
        a.m_Target == b.m_Target && a.m_Resource == b.m_Resource && a.m_Flags == b.m_Flags;

    internal void Skipped(string reason)
    {
        if (reportedSkip)
            return;
        reportedSkip = true;
        DiagnosticStages.Mark("STORAGE_PAIR_REPAIR_SKIPPED", reason);
    }

    internal void Abort(Exception error)
    {
        PublishWitnesses("capture_or_repair_aborted");
        disabled = true;
        Clear();
        Mod.Log.Warn($"Cargo 3 paired storage checkout stopped for this load: {error.GetBaseException().Message}");
    }

    internal void Reset()
    {
        Clear();
        disabled = reportedSkip = reportedFix = false;
    }

    internal void Clear(bool keepWitnesses = false)
    {
        NativeStoragePairHook.Release(this);
        candidates.Clear();
        proposed.Clear();
        nativeSources.Clear();
        accepted.Clear();
        competing.Clear();
        prepared.Clear();
        decoded.Clear();
        watched = uncertain = Resource.NoResource;
        batchSkipped = needsObservation = false;
        if (!keepWitnesses)
            ClearWitnesses();
    }

    private readonly struct BookingRows : NativeFreeStorageRules.IWritableRows<StorageTransferRequest>
    {
        private readonly DynamicBuffer<StorageTransferRequest> buffer;
        internal BookingRows(DynamicBuffer<StorageTransferRequest> buffer) => this.buffer = buffer;
        public int Count => buffer.Length;
        public StorageTransferRequest At(int index) => buffer[index];
        public void Set(int index, StorageTransferRequest row)
        {
            var target = buffer;
            target[index] = row;
        }
        public void Add(StorageTransferRequest row) => buffer.Add(row);
        public void Resize(int length) => buffer.ResizeUninitialized(length);
        public void EnsureCapacity(int capacity) => buffer.EnsureCapacity(capacity);
    }
}
