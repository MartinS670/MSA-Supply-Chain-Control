using System;

namespace MSA.StockTools;

internal static class StockRules
{
    internal static int Available(int stock, long outgoing, int requested, bool clamp)
    {
        if (stock < 0 || outgoing < 0 || requested < 0)
            throw new InvalidOperationException("Invalid stock, commitment or quantity.");
        int free = (int)Math.Max(0L, stock - outgoing);
        if (requested == 0)
            return free;
        if (requested > free && !clamp)
            throw new InvalidOperationException("The requested quantity exceeds unbooked stock.");
        return Math.Min(requested, free);
    }

    // Both resource quantities and total used storage are represented as integers by the game.
    internal static void RequireRepresentableDestinationStock(long stock, long moved)
    {
        if (stock > int.MaxValue - moved)
            throw new InvalidOperationException("The destination stock would exceed the game's numerical limit.");
    }

    internal static bool BookingBlocksMove(int stock, int free, int requested) =>
        requested > free && requested <= stock;

    internal static int IncomingAfterRelease(int outgoing, int incoming)
    {
        if (outgoing <= 0 || incoming < outgoing)
            throw new InvalidOperationException("The incoming booking is smaller than the outgoing booking.");
        return incoming - outgoing;
    }
}
