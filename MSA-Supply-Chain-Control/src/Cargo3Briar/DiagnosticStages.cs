using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace Cargo3.Briar;

internal static class DiagnosticStages
{
    private static readonly HashSet<string> Recorded = new(StringComparer.Ordinal);
    private static bool fileFailed;
    internal static bool FullTestActive { get; set; }
    private static string TraceFile => Path.Combine(Application.persistentDataPath,
        "ModsData", "Cargo3Briar", "STARTUP_DIAG.txt");

    internal static bool TradeGateEnabled =>
        !BriarRuntime.SteeringPaused &&
        (FullTestActive || UiRegistration.Options is { Enabled: true, TestTradeGate: true });

    internal static bool SavedStockOrdersEnabled =>
        !BriarRuntime.SteeringPaused &&
        (FullTestActive || UiRegistration.Options is { Enabled: true, TestStockRefill: true });

    internal static bool StockRefillEnabled => !BriarRuntime.SteeringPaused && (SavedStockOrdersEnabled ||
        UiRegistration.Options is { Enabled: true, StockOrdersConfigured: true });

    internal static void StartProcess()
    {
        Recorded.Clear();
        FullTestActive = false;
        fileFailed = false;
        try
        {
            string path = TraceFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, FormattableString.Invariant($"{DateTime.UtcNow:O} PROCESS_START version={Mod.Version}{Environment.NewLine}"));
        }
        catch (Exception error)
        {
            fileFailed = true;
            Mod.Log.Warn($"Cargo 3 startup trace unavailable: {error.Message}");
        }
    }

    internal static void ResetCity(string purpose)
    {
        Recorded.Clear();
        FullTestActive = false;
        Mark("CITY_PRELOAD", purpose);
    }

    internal static bool FullTestRequested() => false;

    internal static string FreeStorageTrialRequested() => null;

    internal static void Mark(string step, string details = null)
    {
        if (fileFailed || !Recorded.Add(step))
            return;
        try
        {
            File.AppendAllText(TraceFile, FormattableString.Invariant(
                $"{DateTime.UtcNow:O} {step}{(details == null ? "" : " " + details.Replace('\r', ' ').Replace('\n', ' '))}{Environment.NewLine}"));
        }
        catch (Exception error)
        {
            fileFailed = true;
            Mod.Log.Warn($"Cargo 3 startup trace stopped: {error.Message}");
        }
    }
}
