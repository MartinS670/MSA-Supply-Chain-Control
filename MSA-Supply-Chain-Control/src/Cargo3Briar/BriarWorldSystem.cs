using System;
using System.Linq;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Simulation;
using Game.UI;
using Unity.Collections;
using Unity.Entities;

namespace Cargo3.Briar;

public sealed partial class BriarWorldSystem : GameSystemBase, IDefaultSerializable
{
    private static readonly string[] TradeRoles = { "Commercial", "Office", "Industry", "Signature", "Extractor", "Cargo", "Warehouse" };
    private EntityQuery buildings;
    private PrefabSystem prefabs;
    private NameSystem names;
    private SimulationSystem simulation;
    private CityConfigurationSystem cityConfiguration;
    private string savedPolicy = "";
    private StorageRefillingEntry[] recordedRefills;
    private int savedRevision = -1;
    private uint loadedFrame;
    private bool waitingForSimulation;

    protected override void OnCreate()
    {
        base.OnCreate();
        prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
        names = World.GetOrCreateSystemManaged<NameSystem>();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        cityConfiguration = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
        buildings = GetEntityQuery(new EntityQueryDesc
        {
            All = new[] {
                ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<Transform>(),
                ComponentType.ReadOnly<PrefabRef>()
            },
            None = new[] { ComponentType.ReadOnly<Deleted>() }
        });
    }

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        waitingForSimulation = false;
        NativeStorageModeHook.FinishWork();
        NativeStorageModeHook.BindDispatchClock(null, null);
        DiagnosticStages.ResetCity(purpose.ToString());
        BuyerCompatibility.Reset(World);
        EarlyClosedStorage.ResetCity();
        savedPolicy = "";
        recordedRefills = null;
        savedRevision = -1;
        BriarRuntime.Reset();
        base.OnGamePreload(purpose, mode);
    }

    protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
    {
        base.OnGameLoadingComplete(purpose, mode);
        if (mode != GameMode.Game)
            return;
        DiagnosticStages.Mark("CITY_LOADED", $"frame={simulation.frameIndex}");
        Compatibility.InspectLoadedAssemblies();
        try
        {
            if (!GameCompatibility.Verified)
                throw new InvalidOperationException($"Cargo 3 requires game version {GameCompatibility.TargetVersion}. {GameCompatibility.Describe()}");
            if (Compatibility.Cargo2Loaded())
                throw new InvalidOperationException("Cargo 2 is loaded. Activate only one supply chain controller.");
            if (!NativeTradeGate.Verified)
                throw new InvalidOperationException("The native trade interface failed Cargo 3 validation.");
            using var all = buildings.ToEntityArray(Allocator.Temp);
            BriarRuntime.Load(EntityManager, prefabs, names, all,
                cityName: cityConfiguration.cityName, savedPolicy);
            loadedFrame = simulation.frameIndex;
            waitingForSimulation = true;
            DiagnosticStages.Mark("PROFILE_READY", $"frame={loadedFrame} {BriarRuntime.Status}");
            BuyerCompatibility.Bind(World);
            EarlyClosedStorage.Install();
            DiagnosticStages.Mark("EARLY_STORAGE", EarlyClosedStorage.Status);
            NativeStorageModeHook.Install();
            NativeStorageModeHook.BindDispatchClock(simulation, World.GetExistingSystemManaged<StorageCompanySystem>());
            NativeRoadReceiptHook.Install();
            RoadDispatchCompatibility.Bind(World);
            var options = UiRegistration.Options;
            var roles = Array.FindAll(TradeRoles, role => options?.AppliesTo(role) == true);
            DiagnosticStages.Mark("ORDER_CONTROL", "source=ordinary_load " +
                $"scope={(BriarRuntime.WholeMap ? "WholeMap" : "Local")} " +
                $"rules={BriarRuntime.ResolvedRuleCount} " +
                $"trade={(DiagnosticStages.TradeGateEnabled ? "true" : "false")} " +
                $"stock={(DiagnosticStages.StockRefillEnabled ? "true" : "false")} " +
                $"roles={(roles.Length == TradeRoles.Length ? "all" : string.Join(",", roles))}");
            if (options != null)
                DiagnosticStages.Mark("STOCK_SOURCES", $"saved_orders={DiagnosticStages.SavedStockOrdersEnabled} " +
                    string.Join(" ", Array.ConvertAll(TradeRoles, role => $"{role}={options.StockFor(role).Mode}")));
        }
        catch (Exception error)
        {
            DiagnosticStages.FullTestActive = false;
            BriarRuntime.Reset();
            BriarRuntime.Status = error.Message;
            DiagnosticStages.Mark("PROFILE_FAILED", error.ToString());
            Mod.Log.Error($"Cargo 3 rules disabled: {error}");
        }
    }

    public void SetDefaults(Context context) => savedPolicy = "";

    public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
    {
        if (BriarRuntime.HasLoadedProfile)
        {
            var running = World.GetExistingSystemManaged<NativeStockRefill>()?.CaptureRefilling();
            var refills = BriarRuntime.StorageRefillingForSave(running);
            if (savedRevision != BriarRuntime.PolicyRevision ||
                (recordedRefills == null || refills == null ? recordedRefills != refills : !recordedRefills.SequenceEqual(refills)))
            {
                savedPolicy = BriarRuntime.WriteSaveState(refills);
                recordedRefills = refills;
                savedRevision = BriarRuntime.PolicyRevision;
            }
        }
        writer.Write(savedPolicy);
    }

    public void Deserialize<TReader>(TReader reader) where TReader : IReader =>
        reader.Read(out savedPolicy);

    protected override void OnUpdate()
    {
        if (!waitingForSimulation || simulation.frameIndex == loadedFrame)
            return;
        waitingForSimulation = false;
        DiagnosticStages.Mark("SIMULATION_ADVANCED", $"frame={simulation.frameIndex}");
    }
}
