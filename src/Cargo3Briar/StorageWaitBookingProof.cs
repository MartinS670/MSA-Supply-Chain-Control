using System;

namespace Cargo3.Briar;

// A selected route is not a booking. Require matching new in/out amounts on
// each native leg and at least one leg attributable to this commercial pair.
internal static class StorageWaitBookingProof
{
    internal readonly struct LegAmounts
    {
        internal readonly long Outgoing, Incoming;

        internal LegAmounts(long outgoing, long incoming) => (Outgoing, Incoming) = (outgoing, incoming);
    }

    internal static bool TryConfirm(ReadOnlySpan<LegAmounts> before, ReadOnlySpan<LegAmounts> after,
        ReadOnlySpan<bool> attributable, long authorized) =>
        TryConfirm(before, after, attributable, authorized, out _);

    internal static bool TryConfirm(ReadOnlySpan<LegAmounts> before, ReadOnlySpan<LegAmounts> after,
        ReadOnlySpan<bool> attributable, long authorized, out long booked)
    {
        booked = 0;
        if (before.Length == 0 || before.Length != after.Length || before.Length != attributable.Length ||
            authorized <= 0)
            return false;

        long quantity = 0;
        long sharedMinimum = long.MaxValue;
        for (int i = 0; i < before.Length; i++)
        {
            var old = before[i];
            var current = after[i];
            if (old.Outgoing < 0 || old.Incoming < 0 || current.Outgoing < old.Outgoing ||
                current.Incoming < old.Incoming)
                return false;

            long outgoing = current.Outgoing - old.Outgoing;
            long incoming = current.Incoming - old.Incoming;
            if (outgoing != incoming)
                return false;
            // In verified vanilla, AddRequest finds existing rows without
            // writing its local amount change back. Those rows can show the
            // rest of the route, but alone they cannot prove a new booking.
            if (outgoing == 0)
            {
                if (old.Outgoing == 0 || old.Incoming == 0)
                    return false;
                continue;
            }

            if (!attributable[i])
                sharedMinimum = Math.Min(sharedMinimum, outgoing);
            else
            {
                if (outgoing > authorized || quantity != 0 && outgoing != quantity)
                    return false;
                quantity = outgoing;
            }
        }
        if (quantity <= 0 || quantity > sharedMinimum)
            return false;
        booked = quantity;
        return true;
    }
}
