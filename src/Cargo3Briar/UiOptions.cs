#nullable enable
using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Colossal.Json;
using Game;
using Game.Modding;
using Game.SceneFlow;
using Game.Settings;
using Unity.Entities;

namespace Cargo3.Briar;

internal static class UiRegistration
{
    internal static UiOptions? Options { get; private set; }
    private static UiLocale? swedishLocale;
    private static UiLocale? englishLocale;
    private static UiEditor? editor;

    internal static void Load(IMod mod, UpdateSystem updateSystem)
    {
        var options = new UiOptions(mod);
        Options = options;
        AssetDatabase.global.LoadSettings("MSA_Cargo3_Briar", options, new UiOptions(mod));
        options.RegisterInOptionsUI();
        swedishLocale = new UiLocale(options, swedish: true);
        englishLocale = new UiLocale(options, swedish: false);
        var localization = GameManager.instance.localizationManager;
        localization.AddSource("sv-SE", swedishLocale);
        localization.AddSource("en-US", englishLocale);
#if CARGO3_INPUT_DIAGNOSTIC
        DiagnosticStages.Mark("BUILDING_UI_BYPASSED", "selected-info editor and toolbar module disabled for input diagnosis");
#else
        updateSystem.UpdateAt<UiEditor>(SystemUpdatePhase.UIUpdate);
        updateSystem.UpdateAt<UiSection>(SystemUpdatePhase.UIUpdate);
        editor = updateSystem.World.GetOrCreateSystemManaged<UiEditor>();
#endif
    }

    internal static void Dispose()
    {
        if (swedishLocale != null || englishLocale != null)
        {
            var localization = GameManager.instance.localizationManager;
            if (swedishLocale != null) localization.RemoveSource("sv-SE", swedishLocale);
            if (englishLocale != null) localization.RemoveSource("en-US", englishLocale);
        }
        swedishLocale = null;
        englishLocale = null;
        if (editor != null) editor.Close();
        editor = null;
        Options?.UnregisterInOptionsUI();
        Options = null;
    }

    internal static string UiRoleFor(EntityManager em, Entity building) => UiActors.Role(em, building);
}

[FileLocation("MSA_Cargo3_Briar")]
[SettingsUITabOrder("Main", UiOptions.StockTab, "About")]
[SettingsUIGroupOrder("Trade", "Roles", "Defaults", UiOptions.OrderSize, UiOptions.ShopStock, UiOptions.OfficeStock, UiOptions.IndustryStock,
    UiOptions.SignatureStock, UiOptions.ExtractorStock, UiOptions.TerminalStock, UiOptions.WarehouseStock, "About")]
[SettingsUIShowGroupName("Defaults", UiOptions.OrderSize, UiOptions.ShopStock, UiOptions.OfficeStock, UiOptions.IndustryStock,
    UiOptions.SignatureStock, UiOptions.ExtractorStock, UiOptions.TerminalStock, UiOptions.WarehouseStock)]
public sealed partial class UiOptions : ModSetting
{
    internal const string RestoreDefaultsWarningId = "MSA_SupplyChain_RestoreDefaults";
    internal const string RestoreDefaultsWarning = "Restore all mod options to their defaults? City policies stay in the save.";

    internal UiOptions(IMod mod) : base(mod) => SetDefaults();

    [SettingsUISection("Main", "Trade")]
    public bool Enabled { get; set; }
    [SettingsUISection("Main", "Trade")]
    [SettingsUIValueVersion(typeof(UiOptions), nameof(StatusVersion))]
    public string Status => (Enabled || DiagnosticStages.FullTestActive
        ? $"{BriarRuntime.Status} · Trade rules {(DiagnosticStages.TradeGateEnabled ? "on" : "off")} · Stock orders {(DiagnosticStages.StockRefillEnabled ? "on" : "off")}"
        : "Standard game trade") + $" · {InstalledVersion}";
    [SettingsUISection("About", "About")]
    public string InstalledVersion => Mod.Version;
    [SettingsUISection("About", "About")]
    [SettingsUIValueVersion(typeof(UiOptions), nameof(StatusVersion))]
    public string DetectedIntegrations => Compatibility.Status;
    [SettingsUISection("About", "About")]
    [SettingsUIValueVersion(typeof(UiOptions), nameof(StatusVersion))]
    public string PurchaseSystem => BuyerCompatibility.Status;
    [SettingsUISection("Main", "Trade")]
    public bool TestTradeGate { get; set; }
    [SettingsUISection("Main", "Trade")]
    public bool TestStockRefill { get; set; }
    [SettingsUISection("Main", "Trade")]
    public bool PolicyFileTools { get; set; }
    [SettingsUISection("Main", "Roles")]
    public bool Commercial { get; set; }
    [SettingsUISection("Main", "Roles")]
    public bool Office { get; set; }
    [SettingsUISection("Main", "Roles")]
    public bool Industry { get; set; }
    [SettingsUISection("Main", "Roles")]
    public bool Signature { get; set; }
    [SettingsUISection("Main", "Roles")]
    public bool Extractor { get; set; }
    [SettingsUISection("Main", "Roles")]
    public bool Cargo { get; set; }
    [SettingsUISection("Main", "Roles")]
    public bool Warehouse { get; set; }

    [Exclude]
    [SettingsUISection("Main", "Defaults")]
    [SettingsUIButton]
    [SettingsUIConfirmation(RestoreDefaultsWarningId, RestoreDefaultsWarning)]
    public bool RestoreDefaults
    {
        set
        {
            if (!value)
                return;
            SetDefaults();
            ApplyAndSave();
        }
    }

    internal bool AppliesTo(string role) => DiagnosticStages.FullTestActive || Enabled && role switch
    {
        "Commercial" => Commercial,
        "Office" => Office,
        "Industry" => Industry,
        "Signature" => Signature,
        "Extractor" => Extractor,
        "Cargo" => Cargo,
        "Warehouse" => Warehouse,
        _ => true
    };

    public static int StatusVersion => (BriarRuntime.Status, BriarRuntime.SteeringPaused, UiRegistration.Options?.Enabled,
        DiagnosticStages.TradeGateEnabled, DiagnosticStages.StockRefillEnabled, Compatibility.Status,
        BuyerCompatibility.Status).GetHashCode();

    public override void SetDefaults()
    {
        Enabled = true;
        TestTradeGate = true;
        TestStockRefill = true;
        PolicyFileTools = false;
        Commercial = true;
        Office = true;
        Industry = true;
        Signature = true;
        Extractor = true;
        Cargo = true;
        Warehouse = true;
        PartnerWaitMinutes = CentralPartnerWaitDefault;
        SetStockDefaults();
    }
}

internal sealed class UiLocale : IDictionarySource
{
    private readonly UiOptions options;
    private readonly bool swedish;
    internal UiLocale(UiOptions options, bool swedish) => (this.options, this.swedish) = (options, swedish);

    public IEnumerable<KeyValuePair<string, string>> ReadEntries(
        IList<IDictionaryEntryError> errors, Dictionary<string, int> counts)
    {
        var entries = new Dictionary<string, string>
        {
            [options.GetSettingsLocaleID()] = Mod.DisplayName,
            [options.GetOptionTabLocaleID("Main")] = "Supply Chain Control",
            [options.GetOptionTabLocaleID("About")] = "About",
            [options.GetOptionGroupLocaleID("About")] = Mod.DisplayName,
            [options.GetOptionGroupLocaleID("Trade")] = "Trade",
            [options.GetOptionGroupLocaleID("Roles")] = "Building types",
            [options.GetOptionGroupLocaleID("Defaults")] = swedish ? "Standardinställningar" : "Defaults",
            [$"Options.WARNING[{UiOptions.RestoreDefaultsWarningId}]"] = swedish
                ? "Återställ alla moddens inställningar till standard? Stadens policyer ligger kvar i sparfilen."
                : UiOptions.RestoreDefaultsWarning
        };
        Add(nameof(UiOptions.Enabled), "Enable supply chain control",
            "Enables supply chain control for the selected building types.");
        Add(nameof(UiOptions.TestTradeGate), "Apply trade rules",
            "Applies configured buyer and seller rules to new trade.");
        Add(nameof(UiOptions.TestStockRefill), swedish ? "Använd sparade lagerorder" : "Apply saved stock orders",
            swedish ? "Behåller lager- och producentorder från sparade policyer." :
                "Keeps stock and producer orders from saved policies.");
        Add(nameof(UiOptions.PolicyFileTools), "Show Export/Import Policies",
            "Shows the policy file panel in the supply chain control menu. Active policies stay in the city.");
        Add(nameof(UiOptions.RestoreDefaults), swedish ? "Återställ alla standardinställningar" : "Restore all defaults",
            swedish ? "Återställer alla globala inställningar för modden. Stadens sparade regler hanteras i stadens meny."
                : "Restores all global mod options. Manage saved city rules in the city menu.");
        Add(nameof(UiOptions.PartnerWaitMinutes), "Partner wait (game minutes)",
            "The citywide time before a waiting order may trade outside its selected partners.");
        AddStock();
        Add(nameof(UiOptions.Status), "Status", "Shows whether the mod manages trade in the loaded city.");
        Add(nameof(UiOptions.InstalledVersion), "Loaded version", "The mod version loaded by the game.");
        Add(nameof(UiOptions.DetectedIntegrations), "Detected mods", "Assembly versions detected when the city loaded.");
        Add(nameof(UiOptions.PurchaseSystem), "Purchase system", "Shows the game's buyer detected for the final purchase check.");
        Add(nameof(UiOptions.Commercial), "Commercial");
        Add(nameof(UiOptions.Office), "Offices");
        Add(nameof(UiOptions.Industry), "Industry");
        Add(nameof(UiOptions.Signature), "Signature businesses");
        Add(nameof(UiOptions.Extractor), "Extractors");
        Add(nameof(UiOptions.Cargo), "Cargo terminals");
        Add(nameof(UiOptions.Warehouse), "Warehouses");
        return entries;

        void AddStock()
        {
            entries.Add(options.GetOptionTabLocaleID(UiOptions.StockTab), swedish ? "Lagerstyrning" : "Stock planning");
            entries.Add(options.GetOptionGroupLocaleID(UiOptions.OrderSize), swedish ? "Orderstorlek" : "Order size");
            Add(nameof(UiOptions.MaximumOrderTonnes), swedish ? "Högsta orderstorlek (ton)" : "Maximum order size (t)",
                swedish ? "Tak för nya lagerorder som modden skapar för Cargo och lager. Lägre gränser för en vara gäller också. En order kan levereras i flera laster. Välj mellan 50 och 3 000 ton i steg om 50 ton. Standardvärdet är 1 000 ton."
                    : "Limit for new stock orders placed by the mod for cargo terminals and warehouses. Lower resource limits also apply. An order can be delivered in several loads. Choose 50 to 3,000 tonnes in 50-tonne steps. The default is 1,000 tonnes.");
            foreach (var (role, group, localLabel, label) in new[]
            {
                ("Commercial", UiOptions.ShopStock, "Commercial", "Commercial"), ("Office", UiOptions.OfficeStock, "Kontor", "Offices"),
                ("Industry", UiOptions.IndustryStock, "Industri", "Industry"),
                ("Signature", UiOptions.SignatureStock, "Signature", "Signature businesses"),
                ("Extractor", UiOptions.ExtractorStock, "Utvinning", "Extractors"),
                ("Cargo", UiOptions.TerminalStock, "Cargo", "Cargo terminals"),
                ("Warehouse", UiOptions.WarehouseStock, "Lager", "Warehouses")
            })
            {
                bool storage = role is "Cargo" or "Warehouse";
                entries.Add(options.GetOptionGroupLocaleID(group), swedish ? localLabel : label);
                Add(role + "UseVanillaStockOrders", swedish ? "Sparad lagerpolicy · byt till Vanilla" : "Saved stock policy · switch to Vanilla",
                    swedish ? "Använd spelets beställningspunkt för den här byggnadstypen. De sparade lagerreglerna finns kvar i policyn."
                        : "Use the game's reorder point for this building type. The saved stock rules remain in the policy.");
                if (storage)
                    Add(role + "RestoreSavedStockOrders", swedish ? "Använd sparade lagergränser (ton)" : "Use saved stock rules (tonnes)",
                        swedish ? "Välj varans sparade beställningspunkt och mållager i ton. Använd sparade lagerorder behöver vara på."
                            : "Use each resource's saved reorder point and target in tonnes. Apply saved stock orders must be on.");
                else
                {
                    Add(role + "UseStockPercentages", swedish ? "Använd moddens procentgränser" : "Use mod stock percentages",
                        swedish ? "Använd beställningspunkten och mållagret nedan. Urkryssad använder spelets beställningspunkt (Vanilla). En tidigare sparad lagerpolicy gäller tills du gör ett nytt val."
                            : "Use the reorder point and target below. Turning this off uses the game's reorder point (Vanilla). A previously saved stock policy stays active until you choose another mode.");
                    Add(role + "MinPercent", swedish ? "Beställningspunkt (%)" : "Reorder point (%)",
                        swedish ? "Startnivå i procent av lagrets kapacitet för varan." : "Reorder point as a percentage of stock capacity for the good.");
                    Add(role + "TargetPercent", swedish ? "Mållager (%)" : "Target stock (%)",
                        swedish ? "Påfyllnadsmål i procent av lagrets kapacitet för varan." : "Refill target as a percentage of stock capacity for the good.");
                }
                Add(role + "MinTonnes", swedish ? "Minimiorder (ton)" : "Minimum order (t)",
                    swedish ? "0 lämnar den inställningen av. Fungerar även med Vanilla."
                        : "Set 0 to leave this setting off. Works with Vanilla ordering as well.");
            }
        }

        void Add(string property, string title, string? description = null)
        {
            entries.Add(options.GetOptionLabelLocaleID(property), title);
            entries.Add(options.GetOptionDescLocaleID(property),
                description ?? "Applies the saved supply chain rules to this building type.");
        }
    }

    public void Unload() { }
}
