using Colossal.Logging;
using Game;
using Game.Companies;
using Game.Modding;
using Game.Simulation;

namespace MSA.StockTools;

public sealed class Mod : IMod
{
    internal const string Version = "0.1.0-beta.10";
    internal static readonly ILog Log = LogManager.GetLogger("MSAStockTools").SetShowsErrorsInUI(false);

    public void OnLoad(UpdateSystem updateSystem)
    {
        updateSystem.UpdateAt<StockToolUi>(SystemUpdatePhase.UIUpdate);
        if (typeof(StorageTransferRequest).Assembly.ManifestModule.ModuleVersionId == CityBookingClock.VerifiedGameModule)
        {
            updateSystem.UpdateBefore<CityBookingClockBefore, StorageTransferSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<CityBookingClock, StorageTransferSystem>(SystemUpdatePhase.GameSimulation);
        }
        Log.Info($"MSA Stock Tools {Version}");
    }

    public void OnDispose() { }
}
