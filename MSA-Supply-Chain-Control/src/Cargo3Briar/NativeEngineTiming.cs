using System;
using System.Diagnostics;

namespace Cargo3.Briar;

// GameSimulation/MainLoop and the recorder's UIUpdate are managed on the
// same Unity thread. Fixed counters avoid allocations on the measured path.
public static class NativeEngineTiming
{
    private static readonly long[] Counts = new long[13];
    private static readonly long[] CompanyPartialCounts = new long[4];
    private static bool enabled;

    public static bool Enabled
    {
        get => enabled;
        set
        {
            if (enabled == value)
                return;
            enabled = value;
            Array.Clear(Counts, 0, Counts.Length);
            Array.Clear(CompanyPartialCounts, 0, CompanyPartialCounts.Length);
        }
    }

    internal static long Begin() => enabled ? Stopwatch.GetTimestamp() : 0;

    internal static void RecordGate(long started, int tradeRequests)
    {
        if (started == 0)
            return;
        Record(0, started);
        Counts[4] += tradeRequests;
    }

    internal static void RecordSetupWait(long started) => Record(2, started);
    internal static void RecordStock(long started) => Record(5, started);
    internal static void RecordStockWrite(long started) => Record(7, started);
    internal static void RecordAuthorization(long started) => Record(9, started);
    internal static void RecordProduction(long started) => Record(11, started);

    internal static void RecordCompanyPartial(long started, int requests, int eligible)
    {
        if (started == 0)
            return;
        CompanyPartialCounts[0]++;
        CompanyPartialCounts[1] += Stopwatch.GetTimestamp() - started;
        CompanyPartialCounts[2] += requests;
        CompanyPartialCounts[3] += eligible;
    }

    private static void Record(int offset, long started)
    {
        if (started == 0)
            return;
        Counts[offset]++;
        Counts[offset + 1] += Stopwatch.GetTimestamp() - started;
    }

    public static long[] Drain()
    {
        var snapshot = (long[])Counts.Clone();
        Array.Clear(Counts, 0, Counts.Length);
        return snapshot;
    }

    public static long[] DrainCompanyPartial()
    {
        var snapshot = (long[])CompanyPartialCounts.Clone();
        Array.Clear(CompanyPartialCounts, 0, CompanyPartialCounts.Length);
        return snapshot;
    }
}
