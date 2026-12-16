using Colossal.Logging;
using Game;
using Game.Modding;
using Game.Pathfind;
using Game.Simulation;

namespace Cargo3.Briar;

public sealed class Mod : IMod
{
    internal const string DisplayName = "MSA SUPPLY CHAIN CONTROL";
    internal const string Version = "0.4.0-beta.42";
    internal static readonly ILog Log = LogManager.GetLogger("Cargo3Briar").SetShowsErrorsInUI(false);

    public void OnLoad(UpdateSystem updateSystem)
    {
        DiagnosticStages.StartProcess();
        DiagnosticStages.Mark("GAME_COMPATIBILITY", GameCompatibility.Describe());
        updateSystem.UpdateAt<BriarWorldSystem>(SystemUpdatePhase.GameSimulation);
        if (GameCompatibility.Verified)
            RegisterNativeSystems(updateSystem);
        UiRegistration.Load(this, updateSystem);
        DiagnosticStages.Mark("SYSTEMS_REGISTERED");
        Log.Info($"Cargo 3 {Version}");
    }

    private static void RegisterNativeSystems(UpdateSystem updateSystem)
    {
        if (!NativeTradeGate.Verified)
        {
            DiagnosticStages.Mark("NATIVE_TRADE_UNAVAILABLE", GameCompatibility.Describe());
            return;
        }

        updateSystem.UpdateBefore<NativeTradeGate, PathfindQueueSystem>(SystemUpdatePhase.MainLoop);
        updateSystem.UpdateAfter<NativeRouteOutcomeSystem, PathfindResultSystem>(SystemUpdatePhase.MainLoop);
        updateSystem.UpdateBefore<NativeStockRefill, StorageCompanySystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateBefore<NativeProducerInputs, ResourceBuyerSystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateBefore<NativeExtractorRelease, ResourceExporterSystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateBefore<NativeProducerShipments, ResourceExporterSystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateBefore<PartialRoadDispatchSystem, TripNeededSystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateAfter<RoadDepartureConfirmationSystem, EndFrameBarrier>(SystemUpdatePhase.MainLoop);
        NativeBookingAcceptance.Register(updateSystem);
    }

    public void OnDispose()
    {
        EarlyClosedStorage.Uninstall();
        NativeStorageModeHook.Detach();
        NativeStoragePairHook.Detach();
        NativeRoadReceiptHook.Detach();
        DiagnosticStages.FullTestActive = false;
        BriarRuntime.Reset();
        UiRegistration.Dispose();
    }
}
