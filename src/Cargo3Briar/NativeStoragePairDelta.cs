namespace Cargo3.Briar;

internal static class NativeStoragePairDelta
{
    internal static bool TryResolve(bool existed, int before, int observed, int firstAccepted, int totalAccepted,
        out int expected)
    {
        expected = 0;
        if (before < 0 || !existed && before != 0 || firstAccepted <= 0 || firstAccepted > totalAccepted ||
            totalAccepted > int.MaxValue - before)
            return false;

        // The shipping game appends the first event for a missing key. Further
        // events update a local copy. Accept an already repaired original as well
        // so replaying this proof cannot add the same reservation twice.
        int target = before + totalAccepted;
        if (observed != target && observed != (existed ? before : firstAccepted))
            return false;
        expected = target;
        return true;
    }
}
