using System;
using System.Collections.Generic;
using System.Linq;
using Game.Companies;
using Game.Economy;
using Unity.Entities;

namespace MSA.StockTools;

internal readonly record struct CityBookingClockKey(Entity From, Entity To, Resource Good, StorageTransferFlags Mode);
internal readonly record struct CityBookingClockBalance(long OutgoingKg, long IncomingKg, int OutgoingCount, int IncomingCount)
{
    internal bool Empty => OutgoingCount == 0 && IncomingCount == 0;
    internal bool NewPair => OutgoingCount == 1 && IncomingCount == 1 && OutgoingKg > 0 && OutgoingKg == IncomingKg;
}

internal readonly record struct CityBookingMoment(uint Frame, int Year, int Month, int Minute)
{
    internal bool Valid => Year is > 0 and <= 9999 && Month is >= 1 and <= 12 && Minute is >= 0 and < 1440;
    internal string GameDate => FormattableString.Invariant($"{Year:D4}-{Month:D2}");
    internal string GameTime => FormattableString.Invariant($"{Minute / 60:D2}:{Minute % 60:D2}");

    internal static CityBookingMoment? FromGameClock(uint frame, int year, double date, double time)
    {
        if (double.IsNaN(date) || double.IsInfinity(date) || double.IsNaN(time) || double.IsInfinity(time))
            return null;
        // The game's rendering-frame date can include an offset outside 0–1.
        // The year comes independently from the game clock.
        var moment = new CityBookingMoment(frame, year,
            (int)((date - Math.Floor(date)) * 12) + 1, (int)((time - Math.Floor(time)) * 1440));
        return moment.Valid ? moment : null;
    }

    internal int? AgeMinutes(uint currentFrame)
    {
        uint elapsed = unchecked(currentFrame - Frame);
        return elapsed > int.MaxValue ? null : (int)(elapsed * 1440L / 262144L);
    }
}

internal readonly record struct CityBookingClockReceipt(CityBookingMoment Moment, CityBookingClockBalance Balance);
internal readonly record struct CityBookingStamp(uint Frame, string GameDate, string GameTime, int AgeMinutes);

// Every input is the complete content of one observed owner's buffer, including
// explicit empty buffers. Omitted owners retain their preceding observed state.
internal sealed class CityBookingClockState
{
    internal readonly record struct Side(long Kg, int Count);

    private readonly Dictionary<Entity, Dictionary<CityBookingClockKey, Side>> owners = new();
    private readonly Dictionary<CityBookingClockKey, CityBookingClockReceipt> active = new();
    private readonly Dictionary<CityBookingClockKey, CityBookingClockReceipt> saved = new();
    private readonly HashSet<CityBookingClockKey> changed = new();
    private readonly HashSet<CityBookingClockKey> absentBefore = new();

    internal bool NeedsBaseline { get; private set; } = true;
    internal IEnumerable<KeyValuePair<CityBookingClockKey, CityBookingClockReceipt>> Receipts => NeedsBaseline ? saved : active;

    internal static bool Supports(Resource good, StorageTransferFlags mode)
    {
        ulong bits = (ulong)good;
        return bits != 0 && (bits & (bits - 1)) == 0 &&
            good is not (Resource.Money or Resource.Last or Resource.Garbage or
                Resource.UnsortedMail or Resource.LocalMail or Resource.OutgoingMail) &&
            mode is StorageTransferFlags.Car or StorageTransferFlags.Transport;
    }

    internal void Reset()
    {
        owners.Clear();
        active.Clear();
        saved.Clear();
        NeedsBaseline = true;
    }

    internal void Restore(CityBookingClockKey key, CityBookingClockReceipt receipt) => saved[key] = receipt;

    internal void DropUncertainTimes()
    {
        active.Clear();
        saved.Clear();
    }

    internal void Observe(Dictionary<Entity, Dictionary<CityBookingClockKey, Side>> replacements,
        CityBookingMoment? bookingMoment = null)
    {
        if (NeedsBaseline && bookingMoment.HasValue)
            return;

        changed.Clear();
        absentBefore.Clear();
        foreach (var owner in replacements)
        {
            if (owners.TryGetValue(owner.Key, out var previous))
                changed.UnionWith(previous.Keys);
            changed.UnionWith(owner.Value.Keys);
        }

        if (bookingMoment.HasValue)
        {
            foreach (var key in changed)
                if (owners.ContainsKey(key.From) && owners.ContainsKey(key.To) && Balance(key).Empty)
                    absentBefore.Add(key);
        }

        foreach (var owner in replacements)
            owners[owner.Key] = owner.Value;

        if (NeedsBaseline)
        {
            foreach (var entry in saved)
            {
                var balance = Balance(entry.Key);
                if (!balance.Empty && balance == entry.Value.Balance)
                    active.Add(entry.Key, entry.Value);
            }
            saved.Clear();
            NeedsBaseline = false;
        }

        foreach (var key in changed)
        {
            var balance = Balance(key);
            if (balance.Empty)
                active.Remove(key);
            else if (active.TryGetValue(key, out var prior))
                active[key] = prior with { Balance = balance };
            else if (bookingMoment is { Valid: true } moment && absentBefore.Contains(key) && balance.NewPair)
                active.Add(key, new CityBookingClockReceipt(moment, balance));
        }
    }

    internal CityBookingStamp? Read(CityBookingClockKey key, uint currentFrame, CityBookingClockBalance? loadProof = null)
    {
        var records = NeedsBaseline ? saved : active;
        if (!records.TryGetValue(key, out var receipt) ||
            NeedsBaseline && (!loadProof.HasValue || loadProof.Value != receipt.Balance) ||
            receipt.Moment.AgeMinutes(currentFrame) is not { } age)
            return null;

        // A paused queue scan has the actual current balances. Keep the saved
        // proof in step with a partial manual cancellation on that same row.
        if (!NeedsBaseline && loadProof is { Empty: false } current && current != receipt.Balance)
            active[key] = receipt with { Balance = current };

        return new CityBookingStamp(receipt.Moment.Frame, receipt.Moment.GameDate, receipt.Moment.GameTime, age);
    }

    internal void Prune(Func<Entity, bool> exists)
    {
        foreach (var owner in owners.Keys.Where(owner => !exists(owner)).ToArray())
            owners.Remove(owner);
        foreach (var key in active.Keys.Where(key => !exists(key.From) || !exists(key.To)).ToArray())
            active.Remove(key);
    }

    private CityBookingClockBalance Balance(CityBookingClockKey key)
    {
        Side outgoing = owners.TryGetValue(key.From, out var a) && a.TryGetValue(key, out var from) ? from : default;
        Side incoming = owners.TryGetValue(key.To, out var b) && b.TryGetValue(key, out var to) ? to : default;
        return new CityBookingClockBalance(outgoing.Kg, incoming.Kg, outgoing.Count, incoming.Count);
    }
}
