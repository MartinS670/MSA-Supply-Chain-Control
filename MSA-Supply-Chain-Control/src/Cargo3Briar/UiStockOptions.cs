using System;
using Colossal.Json;
using Game.Settings;

namespace Cargo3.Briar;

public sealed partial class UiOptions
{
    internal const string StockTab = "Stock";
    internal const string OrderSize = "OrderSize";
    internal const string ShopStock = "ShopStock";
    internal const string OfficeStock = "OfficeStock";
    internal const string IndustryStock = "IndustryStock";
    internal const string SignatureStock = "SignatureStock";
    internal const string ExtractorStock = "ExtractorStock";
    internal const string TerminalStock = "TerminalStock";
    internal const string WarehouseStock = "WarehouseStock";
    internal const int DefaultMaximumOrderTonnes = 1_000;
    private const int MaximumOrderTonnesStep = 50;
    private const int MaximumOrderTonnesLimit = 3_000;
    private int maximumOrderTonnes = DefaultMaximumOrderTonnes;

    [SettingsUISection(StockTab, OrderSize)]
    [SettingsUISlider(min = MaximumOrderTonnesStep, max = MaximumOrderTonnesLimit, step = MaximumOrderTonnesStep)]
    public int MaximumOrderTonnes
    {
        get => maximumOrderTonnes;
        // Legacy settings and imported policies use the same normalization as the slider.
        set => maximumOrderTonnes = value is < MaximumOrderTonnesStep or > MaximumOrderTonnesLimit
            ? DefaultMaximumOrderTonnes : value - value % MaximumOrderTonnesStep;
    }

    internal int MaximumStorageOrderKg => MaximumOrderTonnes * 1_000;

    internal bool StockOrdersConfigured => CompanyStockOrdersConfigured;

    internal bool CompanyStockOrdersConfigured => HasCompanyStockOrders(skipSignature: false);

    internal bool HasCompanyStockOrders(bool skipSignature) =>
        CommercialOrders == StockOrderSource.Cargo3 && AppliesTo("Commercial") ||
        OfficeOrders == StockOrderSource.Cargo3 && AppliesTo("Office") ||
        IndustryOrders == StockOrderSource.Cargo3 && AppliesTo("Industry") ||
        !skipSignature && SignatureOrders == StockOrderSource.Cargo3 && AppliesTo("Signature") ||
        ExtractorOrders == StockOrderSource.Cargo3 && AppliesTo("Extractor");

    internal bool StockMinimumConfigured => CommercialMinTonnes > 0 && AppliesTo("Commercial") ||
        OfficeMinTonnes > 0 && AppliesTo("Office") || IndustryMinTonnes > 0 && AppliesTo("Industry") ||
        SignatureMinTonnes > 0 && AppliesTo("Signature") || ExtractorMinTonnes > 0 && AppliesTo("Extractor") ||
        CargoMinTonnes > 0 && AppliesTo("Cargo") || WarehouseMinTonnes > 0 && AppliesTo("Warehouse");

    internal (StockOrderSource Mode, int Minimum, int Target, int MinOrderKg) StockFor(string role)
    {
        var (mode, min, target, tonnes) = role switch
        {
            "Commercial" => (CommercialOrders, CommercialMinPercent, CommercialTargetPercent, CommercialMinTonnes),
            "Office" => (OfficeOrders, OfficeMinPercent, OfficeTargetPercent, OfficeMinTonnes),
            "Industry" => (IndustryOrders, IndustryMinPercent, IndustryTargetPercent, IndustryMinTonnes),
            "Signature" => (SignatureOrders, SignatureMinPercent, SignatureTargetPercent, SignatureMinTonnes),
            "Extractor" => (ExtractorOrders, ExtractorMinPercent, ExtractorTargetPercent, ExtractorMinTonnes),
            "Cargo" => (CargoOrders, 0, 0, CargoMinTonnes),
            "Warehouse" => (WarehouseOrders, 0, 0, WarehouseMinTonnes),
            _ => (StockOrderSource.Vanilla, 60, 90, 0f)
        };
        int maximum = Math.Clamp(target, 1, 100);
        return (mode, Math.Clamp(min, 0, maximum), maximum, (int)Math.Round(Math.Clamp(tonnes, 0, 1000) * 1000));
    }

    private void SetStockDefaults()
    {
        MaximumOrderTonnes = DefaultMaximumOrderTonnes;
        CommercialOrders = OfficeOrders = ExtractorOrders = StockOrderSource.Vanilla;
        IndustryOrders = SignatureOrders = CargoOrders = WarehouseOrders = StockOrderSource.SavedRules;
        CommercialMinPercent = OfficeMinPercent = IndustryMinPercent = SignatureMinPercent = ExtractorMinPercent = 60;
        CommercialTargetPercent = OfficeTargetPercent = IndustryTargetPercent = SignatureTargetPercent =
            ExtractorTargetPercent = 90;
        CommercialMinTonnes = OfficeMinTonnes = IndustryMinTonnes = SignatureMinTonnes = ExtractorMinTonnes =
            CargoMinTonnes = WarehouseMinTonnes = 0;
    }

    // Existing settings may contain the beta 20/21 percentage mode for storage.
    private static StockOrderSource AbsoluteStorageMode(StockOrderSource mode) =>
        mode == StockOrderSource.Vanilla ? StockOrderSource.Vanilla : StockOrderSource.SavedRules;

    private static StockOrderSource ModeForPercentageSetting(bool enabled) =>
        enabled ? StockOrderSource.Cargo3 : StockOrderSource.Vanilla;

    // The hidden enum is the persisted setting. Excluding the UI controls from the
    // settings file prevents loading a checkbox value from replacing SavedRules.
    [SettingsUIHidden]
    public StockOrderSource CommercialOrders { get; set; }

    [Exclude]
    [SettingsUISection(StockTab, ShopStock)]
    public bool CommercialUseStockPercentages
    {
        get => CommercialOrders == StockOrderSource.Cargo3;
        set => CommercialOrders = ModeForPercentageSetting(value);
    }

    [Exclude]
    [SettingsUISection(StockTab, ShopStock)]
    [SettingsUIButton]
    [SettingsUIHideByCondition(typeof(UiOptions), nameof(HideCommercialSavedStockChoice))]
    public bool CommercialUseVanillaStockOrders
    {
        set
        {
            if (!value)
                return;
            CommercialUseStockPercentages = false;
            ApplyAndSave();
        }
    }

    private bool HideCommercialSavedStockChoice() => CommercialOrders != StockOrderSource.SavedRules;

    [SettingsUISection(StockTab, ShopStock)]
    [SettingsUISlider(min = 0, max = 100, step = 1)]
    public int CommercialMinPercent { get; set; }

    [SettingsUISection(StockTab, ShopStock)]
    [SettingsUISlider(min = 1, max = 100, step = 1)]
    public int CommercialTargetPercent { get; set; }

    [SettingsUISection(StockTab, ShopStock)]
    [SettingsUISlider(min = 0, max = 1000, step = 0.1f)]
    public float CommercialMinTonnes { get; set; }

    [SettingsUIHidden]
    public StockOrderSource OfficeOrders { get; set; }

    [Exclude]
    [SettingsUISection(StockTab, OfficeStock)]
    public bool OfficeUseStockPercentages
    {
        get => OfficeOrders == StockOrderSource.Cargo3;
        set => OfficeOrders = ModeForPercentageSetting(value);
    }

    [Exclude]
    [SettingsUISection(StockTab, OfficeStock)]
    [SettingsUIButton]
    [SettingsUIHideByCondition(typeof(UiOptions), nameof(HideOfficeSavedStockChoice))]
    public bool OfficeUseVanillaStockOrders
    {
        set
        {
            if (!value)
                return;
            OfficeUseStockPercentages = false;
            ApplyAndSave();
        }
    }

    private bool HideOfficeSavedStockChoice() => OfficeOrders != StockOrderSource.SavedRules;

    [SettingsUISection(StockTab, OfficeStock)]
    [SettingsUISlider(min = 0, max = 100, step = 1)]
    public int OfficeMinPercent { get; set; }

    [SettingsUISection(StockTab, OfficeStock)]
    [SettingsUISlider(min = 1, max = 100, step = 1)]
    public int OfficeTargetPercent { get; set; }

    [SettingsUISection(StockTab, OfficeStock)]
    [SettingsUISlider(min = 0, max = 1000, step = 0.1f)]
    public float OfficeMinTonnes { get; set; }

    [SettingsUIHidden]
    public StockOrderSource IndustryOrders { get; set; }

    [Exclude]
    [SettingsUISection(StockTab, IndustryStock)]
    public bool IndustryUseStockPercentages
    {
        get => IndustryOrders == StockOrderSource.Cargo3;
        set => IndustryOrders = ModeForPercentageSetting(value);
    }

    [Exclude]
    [SettingsUISection(StockTab, IndustryStock)]
    [SettingsUIButton]
    [SettingsUIHideByCondition(typeof(UiOptions), nameof(HideIndustrySavedStockChoice))]
    public bool IndustryUseVanillaStockOrders
    {
        set
        {
            if (!value)
                return;
            IndustryUseStockPercentages = false;
            ApplyAndSave();
        }
    }

    private bool HideIndustrySavedStockChoice() => IndustryOrders != StockOrderSource.SavedRules;

    [SettingsUISection(StockTab, IndustryStock)]
    [SettingsUISlider(min = 0, max = 100, step = 1)]
    public int IndustryMinPercent { get; set; }

    [SettingsUISection(StockTab, IndustryStock)]
    [SettingsUISlider(min = 1, max = 100, step = 1)]
    public int IndustryTargetPercent { get; set; }

    [SettingsUISection(StockTab, IndustryStock)]
    [SettingsUISlider(min = 0, max = 1000, step = 0.1f)]
    public float IndustryMinTonnes { get; set; }

    [SettingsUIHidden]
    public StockOrderSource SignatureOrders { get; set; }

    [Exclude]
    [SettingsUISection(StockTab, SignatureStock)]
    public bool SignatureUseStockPercentages
    {
        get => SignatureOrders == StockOrderSource.Cargo3;
        set => SignatureOrders = ModeForPercentageSetting(value);
    }

    [Exclude]
    [SettingsUISection(StockTab, SignatureStock)]
    [SettingsUIButton]
    [SettingsUIHideByCondition(typeof(UiOptions), nameof(HideSignatureSavedStockChoice))]
    public bool SignatureUseVanillaStockOrders
    {
        set
        {
            if (!value)
                return;
            SignatureUseStockPercentages = false;
            ApplyAndSave();
        }
    }

    private bool HideSignatureSavedStockChoice() => SignatureOrders != StockOrderSource.SavedRules;

    [SettingsUISection(StockTab, SignatureStock)]
    [SettingsUISlider(min = 0, max = 100, step = 1)]
    public int SignatureMinPercent { get; set; }

    [SettingsUISection(StockTab, SignatureStock)]
    [SettingsUISlider(min = 1, max = 100, step = 1)]
    public int SignatureTargetPercent { get; set; }

    [SettingsUISection(StockTab, SignatureStock)]
    [SettingsUISlider(min = 0, max = 1000, step = 0.1f)]
    public float SignatureMinTonnes { get; set; }

    [SettingsUIHidden]
    public StockOrderSource ExtractorOrders { get; set; }

    [Exclude]
    [SettingsUISection(StockTab, ExtractorStock)]
    public bool ExtractorUseStockPercentages
    {
        get => ExtractorOrders == StockOrderSource.Cargo3;
        set => ExtractorOrders = ModeForPercentageSetting(value);
    }

    [Exclude]
    [SettingsUISection(StockTab, ExtractorStock)]
    [SettingsUIButton]
    [SettingsUIHideByCondition(typeof(UiOptions), nameof(HideExtractorSavedStockChoice))]
    public bool ExtractorUseVanillaStockOrders
    {
        set
        {
            if (!value)
                return;
            ExtractorUseStockPercentages = false;
            ApplyAndSave();
        }
    }

    private bool HideExtractorSavedStockChoice() => ExtractorOrders != StockOrderSource.SavedRules;

    [SettingsUISection(StockTab, ExtractorStock)]
    [SettingsUISlider(min = 0, max = 100, step = 1)]
    public int ExtractorMinPercent { get; set; }

    [SettingsUISection(StockTab, ExtractorStock)]
    [SettingsUISlider(min = 1, max = 100, step = 1)]
    public int ExtractorTargetPercent { get; set; }

    [SettingsUISection(StockTab, ExtractorStock)]
    [SettingsUISlider(min = 0, max = 1000, step = 0.1f)]
    public float ExtractorMinTonnes { get; set; }

    private StockOrderSource cargoOrders;

    [SettingsUIHidden]
    public StockOrderSource CargoOrders
    {
        get => cargoOrders;
        set => cargoOrders = AbsoluteStorageMode(value);
    }

    [Exclude]
    [SettingsUISection(StockTab, TerminalStock)]
    [SettingsUIButton]
    [SettingsUIHideByCondition(typeof(UiOptions), nameof(HideCargoSavedStockChoice))]
    public bool CargoUseVanillaStockOrders
    {
        set
        {
            if (!value)
                return;
            CargoOrders = StockOrderSource.Vanilla;
            ApplyAndSave();
        }
    }

    private bool HideCargoSavedStockChoice() => CargoOrders != StockOrderSource.SavedRules;

    [Exclude]
    [SettingsUISection(StockTab, TerminalStock)]
    [SettingsUIButton]
    [SettingsUIHideByCondition(typeof(UiOptions), nameof(HideCargoRestoreSavedStockOrders))]
    public bool CargoRestoreSavedStockOrders
    {
        set
        {
            if (!value)
                return;
            CargoOrders = StockOrderSource.SavedRules;
            ApplyAndSave();
        }
    }

    private bool HideCargoRestoreSavedStockOrders() => CargoOrders == StockOrderSource.SavedRules;

    [SettingsUISection(StockTab, TerminalStock)]
    [SettingsUISlider(min = 0, max = 1000, step = 0.1f)]
    public float CargoMinTonnes { get; set; }

    private StockOrderSource warehouseOrders;

    [SettingsUIHidden]
    public StockOrderSource WarehouseOrders
    {
        get => warehouseOrders;
        set => warehouseOrders = AbsoluteStorageMode(value);
    }

    [Exclude]
    [SettingsUISection(StockTab, WarehouseStock)]
    [SettingsUIButton]
    [SettingsUIHideByCondition(typeof(UiOptions), nameof(HideWarehouseSavedStockChoice))]
    public bool WarehouseUseVanillaStockOrders
    {
        set
        {
            if (!value)
                return;
            WarehouseOrders = StockOrderSource.Vanilla;
            ApplyAndSave();
        }
    }

    private bool HideWarehouseSavedStockChoice() => WarehouseOrders != StockOrderSource.SavedRules;

    [Exclude]
    [SettingsUISection(StockTab, WarehouseStock)]
    [SettingsUIButton]
    [SettingsUIHideByCondition(typeof(UiOptions), nameof(HideWarehouseRestoreSavedStockOrders))]
    public bool WarehouseRestoreSavedStockOrders
    {
        set
        {
            if (!value)
                return;
            WarehouseOrders = StockOrderSource.SavedRules;
            ApplyAndSave();
        }
    }

    private bool HideWarehouseRestoreSavedStockOrders() => WarehouseOrders == StockOrderSource.SavedRules;

    [SettingsUISection(StockTab, WarehouseStock)]
    [SettingsUISlider(min = 0, max = 1000, step = 0.1f)]
    public float WarehouseMinTonnes { get; set; }
}
