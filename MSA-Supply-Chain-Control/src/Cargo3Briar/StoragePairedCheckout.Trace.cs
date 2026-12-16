using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Unity.Entities;

namespace Cargo3.Briar;

internal sealed partial class StoragePairedCheckout
{
    private const int MaxWitnesses = 16;
    private Dictionary<Entity, TransactionWitness> witnesses;
    private List<NativeFreeStorageRules.Leg<Entity>> witnessRoute;
    private bool witnessQueueComplete;

    private bool HasWitnesses => witnesses is { Count: > 0 };

    private sealed class TransactionWitness
    {
        internal readonly PathInformation Path;
        internal readonly Resource Goods;
        internal readonly int LimitKg, RequestedKg;
        internal readonly uint RequestFrame;
        internal bool HasEvent;
        internal int EventKg;
        internal string EventStatus;
        internal List<WitnessLeg> Legs;

        internal TransactionWitness(PathInformation path, Resource goods, int limitKg, int requestedKg, uint requestFrame) =>
            (Path, Goods, LimitKg, RequestedKg, RequestFrame) = (path, goods, limitKg, requestedKg, requestFrame);
    }

    private sealed class WitnessLeg
    {
        internal readonly LegKey Key;
        internal readonly string Before;
        internal string Native = "?/?";

        internal WitnessLeg(LegKey key, string before) => (Key, Before) = (key, before);
    }

    private void AddWitness(Entity carrier, PathInformation path, Resource goods, int limitKg, int requestedKg, uint requestFrame)
    {
        witnesses ??= new Dictionary<Entity, TransactionWitness>();
        if (witnesses.Count < MaxWitnesses)
            witnesses.TryAdd(carrier, new TransactionWitness(path, goods, limitKg, requestedKg, requestFrame));
    }

    private void ObserveWitness(Entity carrier, Entity partner, Resource goods, int signedKg)
    {
        if (witnesses == null || !witnesses.TryGetValue(carrier, out var witness))
            return;
        if (witness.HasEvent)
        {
            witness.EventKg = 0;
            witness.EventStatus = "multiple_events_for_carrier";
            witness.Legs = null;
            return;
        }

        witness.HasEvent = true;
        try
        {
            if (goods != witness.Goods || signedKg == 0 || signedKg == int.MinValue ||
                Math.Sign(signedKg) != Math.Sign(witness.LimitKg) || Math.Abs(signedKg) > Math.Abs(witness.LimitKg) ||
                !manager.Exists(carrier) || !manager.HasComponent<PathInformation>(carrier))
            {
                witness.EventStatus = "native_event_unverified_request";
                return;
            }
            var actualPath = manager.GetComponentData<PathInformation>(carrier);
            Entity expectedPartner = signedKg < 0 ? actualPath.m_Origin : actualPath.m_Destination;
            if (partner != expectedPartner || !SamePath(witness.Path, actualPath) ||
                !NativeFreeStorageRules.OwnerMatches(carrier, actualPath.m_Origin, actualPath.m_Destination, signedKg))
            {
                witness.EventStatus = "native_event_unverified_path";
                return;
            }

            witness.EventKg = signedKg;
            witnessRoute ??= new List<NativeFreeStorageRules.Leg<Entity>>();
            if (!manager.HasBuffer<PathElement>(carrier) ||
                !NativeFreeStoragePath.TryReadLegs(manager, actualPath, manager.GetBuffer<PathElement>(carrier, true),
                    witnessRoute, out _))
            {
                witness.EventStatus = "native_event_unmapped_legs";
                return;
            }

            witness.Legs = new List<WitnessLeg>(witnessRoute.Count);
            foreach (var section in witnessRoute)
            {
                var key = new LegKey(section.From, section.To, goods, (StorageTransferFlags)section.Flags);
                witness.Legs.Add(new WitnessLeg(key, ReadWitnessPair(key)));
            }
            witness.EventStatus = "confirmed_native_event";
        }
        catch (Exception error)
        {
            witness.EventStatus = "witness_read_failed";
            witness.Legs = null;
            Mod.Log.Warn($"Cargo 3 could not read the selected storage transaction: {error.Message}");
        }
    }

    internal void MarkWitnessQueueComplete() => witnessQueueComplete = HasWitnesses;

    private string ReadWitnessPair(LegKey key) =>
        WitnessBalance(key.From, key.To, key.Goods, key.Flags) + "/" +
        WitnessBalance(key.To, key.From, key.Goods, key.Flags | StorageTransferFlags.Incoming);

    private string WitnessBalance(Entity actor, Entity target, Resource goods, StorageTransferFlags flags)
    {
        if (!TryRead(actor, target, goods, flags, out var row))
            return "?";
        return row.Index < 0 ? "-" : row.Row.m_Amount.ToString(CultureInfo.InvariantCulture);
    }

    private void CaptureWitnessNativeBalances()
    {
        if (!HasWitnesses)
            return;
        foreach (var witness in witnesses.Values)
        {
            if (witness.Legs == null)
                continue;
            try
            {
                foreach (var leg in witness.Legs)
                    leg.Native = ReadWitnessPair(leg.Key);
            }
            catch (Exception error)
            {
                witness.EventStatus = "witness_native_balance_read_failed";
                Mod.Log.Warn($"Cargo 3 could not read the selected storage transaction after booking: {error.Message}");
            }
        }
    }

    private void PublishWitnesses(string failure)
    {
        if (!HasWitnesses)
            return;
        foreach (var pair in witnesses)
        {
            try { PublishWitness(pair.Key, pair.Value, failure); }
            catch (Exception error) { Mod.Log.Warn($"Cargo 3 could not publish the selected storage transaction: {error.Message}"); }
        }
    }

    private void PublishWitness(Entity carrier, TransactionWitness witness, string failure)
    {
        string status = failure ?? witness.EventStatus ?? (witnessQueueComplete ? "no_native_event" : "native_queue_unobserved");
        var legs = new StringBuilder();
        bool shared = false;
        bool unreliable = false;
        if (witness.Legs != null)
            foreach (var leg in witness.Legs)
            {
                string final = "?/?";
                if (failure == null)
                {
                    try { final = ReadWitnessPair(leg.Key); }
                    catch (Exception error)
                    {
                        Mod.Log.Warn($"Cargo 3 could not read the selected storage transaction after repair: {error.Message}");
                    }
                }
                shared |= competing.Contains(leg.Key) ||
                    accepted.TryGetValue(leg.Key, out var amount) && amount.Total != Math.Abs(witness.EventKg);
                unreliable |= leg.Before.IndexOf('?') >= 0 || leg.Native.IndexOf('?') >= 0 || final.IndexOf('?') >= 0;
                if (legs.Length != 0)
                    legs.Append(',');
                legs.Append(FormattableString.Invariant(
                    $"{leg.Key.From.Index}:{leg.Key.From.Version}>{leg.Key.To.Index}:{leg.Key.To.Version}~{(int)leg.Key.Flags}~{leg.Before}~{leg.Native}~{final}"));
            }
        if (status == "confirmed_native_event" && (!witnessQueueComplete || shared || unreliable ||
            (uncertain & witness.Goods) != 0 || batchSkipped))
            status = "native_event_with_ambiguous_booking";

        NativeStorageTransactionTrace.Record(frame, witness.RequestFrame, carrier, witness.Path.m_Origin,
            witness.Path.m_Destination, witness.Goods, witness.EventKg, FormattableString.Invariant(
                $"status={status}|requested_kg={witness.RequestedKg}|checkout_limit_kg={witness.LimitKg}|legs={legs}"));
    }

    private void ClearWitnesses()
    {
        witnesses?.Clear();
        witnessRoute?.Clear();
        witnessQueueComplete = false;
    }
}
