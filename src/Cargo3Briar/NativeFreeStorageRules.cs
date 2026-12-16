using System;
using System.Collections.Generic;

namespace Cargo3.Briar;

internal static class NativeFreeStorageRules
{
    internal const int Car = 1;
    internal const int Transport = 2;
    internal const int Track = 4;
    internal const int Incoming = 8;

    internal readonly struct PathStep<T>
    {
        internal readonly int Flags;
        internal readonly T First, Second;

        internal PathStep(int flags, T first = default, T second = default) =>
            (Flags, First, Second) = (flags, first, second);
    }

    internal readonly struct Leg<T>
    {
        internal readonly T From, To;
        internal readonly int Flags;

        internal Leg(T from, T to, int flags) => (From, To, Flags) = (from, to, flags);
    }

    internal static bool TrySplit<T>(T origin, T destination, T none, IEnumerable<PathStep<T>> steps,
        List<Leg<T>> legs, out string reason)
    {
        var identity = EqualityComparer<T>.Default;
        var seen = new HashSet<T> { origin };
        T previous = origin;
        int flags = 0;
        legs.Clear();
        reason = "route_missing_transport_or_revisits_node";
        foreach (var step in steps)
        {
            if (!Add(step.First))
                return false;
            flags |= step.Flags;
            if (!Add(step.Second))
                return false;
        }
        if (!Add(destination) || legs.Count == 0)
            return false;
        reason = "";
        return true;

        bool Add(T next)
        {
            if (identity.Equals(next, none) || identity.Equals(next, previous))
                return true;
            if (flags == 0 || legs.Count >= 256 || !seen.Add(next))
                return false;
            legs.Add(new Leg<T>(previous, next, flags));
            previous = next;
            flags = 0;
            return true;
        }
    }

    internal static bool OwnerMatches<T>(T carrier, T origin, T destination, int signedAmount) =>
        signedAmount != 0 && signedAmount != int.MinValue &&
        EqualityComparer<T>.Default.Equals(carrier, signedAmount < 0 ? destination : origin);

    internal static long NetRoom(BookingStock stock) =>
        stock.Stock >= 0 && stock.Used >= stock.Stock && stock.AllIncoming >= 0 &&
        stock.Capacity >= stock.Used && stock.AllIncoming <= stock.Capacity - stock.Used
            ? stock.Capacity - stock.Used - stock.AllIncoming : 0;

    internal static bool HasSourceStock(BookingStock stock, int amount) =>
        amount > 0 && stock.Stock >= 0 && stock.Outgoing >= 0 &&
        stock.Outgoing <= stock.Stock && amount <= stock.Stock - stock.Outgoing;

    internal readonly struct Claims
    {
        internal readonly long Incoming, AllIncoming, Outgoing;

        internal Claims(long incoming, long allIncoming, long outgoing) =>
            (Incoming, AllIncoming, Outgoing) = (incoming, allIncoming, outgoing);

        internal BookingStock ApplySince(BookingStock stock, Claims included) => new BookingStock(
            stock.Stock, stock.Used, stock.Capacity,
            stock.Incoming + Incoming - included.Incoming,
            stock.AllIncoming + AllIncoming - included.AllIncoming,
            stock.Outgoing + Outgoing - included.Outgoing);
    }

    internal static bool TryAddVolume(int oldAmount, int amount, out int result)
    {
        result = 0;
        if (oldAmount < 0 || amount <= 0 || oldAmount > int.MaxValue - amount)
            return false;
        result = oldAmount + amount;
        return true;
    }

    internal sealed class BufferEdit<TRow>
    {
        internal readonly int OriginalLength;
        internal readonly List<RowEdit<TRow>> Rows = new();
        internal int Appends;

        internal BufferEdit(int originalLength) => OriginalLength = originalLength;
    }

    internal readonly struct RowEdit<TRow>
    {
        internal readonly int Index;
        internal readonly TRow Before, After;

        internal RowEdit(int index, TRow before, TRow after) => (Index, Before, After) = (index, before, after);
    }

    internal interface IWritableRows<TRow>
    {
        int Count { get; }
        TRow At(int index);
        void Set(int index, TRow row);
        void Add(TRow row);
        void Resize(int length);
        void EnsureCapacity(int length);
    }

    internal static void Commit<TActor, TRow, TBuffer>(IReadOnlyDictionary<TActor, BufferEdit<TRow>> plan,
        Func<TActor, TBuffer> open, Func<TRow, TRow, bool> sameKey, Func<TRow, TRow, bool> same,
        Action consumeRequest = null)
        where TBuffer : IWritableRows<TRow>
    {
        foreach (var entry in plan)
        {
            var buffer = open(entry.Key);
            var before = entry.Value;
            if (buffer.Count != before.OriginalLength)
                throw new InvalidOperationException("Native booking rows changed after preflight.");
            foreach (var row in before.Rows)
                if (Find(buffer, row.After, sameKey) != row.Index ||
                    (row.Index >= 0 && !same(buffer.At(row.Index), row.Before)))
                    throw new InvalidOperationException("Native booking row changed after preflight.");
            buffer.EnsureCapacity(checked(before.OriginalLength + before.Appends));
        }

        try
        {
            foreach (var entry in plan)
            {
                var buffer = open(entry.Key);
                var before = entry.Value;
                foreach (var row in before.Rows)
                {
                    if (row.Index < 0)
                        buffer.Add(row.After);
                    else
                        buffer.Set(row.Index, row.After);
                }
                foreach (var row in before.Rows)
                {
                    int index = Find(buffer, row.After, sameKey);
                    if (index < 0 || !same(buffer.At(index), row.After))
                        throw new InvalidOperationException("Native booking verification failed.");
                }
            }
            consumeRequest?.Invoke();
        }
        catch (Exception commitError)
        {
            try
            {
                foreach (var entry in plan)
                {
                    var buffer = open(entry.Key);
                    var before = entry.Value;
                    foreach (var row in before.Rows)
                        if (row.Index >= 0)
                            buffer.Set(row.Index, row.Before);
                    buffer.Resize(before.OriginalLength);
                    foreach (var row in before.Rows)
                        if (Find(buffer, row.After, sameKey) != row.Index ||
                            (row.Index >= 0 && !same(buffer.At(row.Index), row.Before)))
                            throw new InvalidOperationException("Free booking rollback did not restore the original row.");
                }
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException("Free booking rollback could not be verified.", commitError, rollbackError);
            }
            throw;
        }
    }

    private static int Find<TRow, TBuffer>(TBuffer buffer, TRow key, Func<TRow, TRow, bool> sameKey)
        where TBuffer : IWritableRows<TRow>
    {
        int index = -1;
        for (int i = 0; i < buffer.Count; i++)
        {
            if (!sameKey(buffer.At(i), key))
                continue;
            if (index >= 0)
                return -2;
            index = i;
        }
        return index;
    }
}
