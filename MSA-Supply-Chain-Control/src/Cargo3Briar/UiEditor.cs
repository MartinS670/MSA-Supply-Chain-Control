#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Areas;
using Game.Buildings;
using Game.City;
using Game.Economy;
using Game.Rendering;
using Game.UI;
using Game.UI.InGame;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Unity.Entities;

namespace Cargo3.Briar;

public sealed partial class UiSection : InfoSectionBase
{
    private UiEditor editor = null!;
    private Entity lastSelection;
    private int refreshWait;
    protected override string group => "Cargo3BriarSection";

    protected override void OnCreate()
    {
        base.OnCreate();
        editor = World.GetOrCreateSystemManaged<UiEditor>();
        World.GetOrCreateSystemManaged<SelectedInfoUISystem>().AddTopSection(this);
        AddBinding(new TriggerBinding(UiEditor.Group, "openSelected", OpenSelected));
    }

    protected override void Reset() { }
    protected override void OnProcess() { }

    protected override void OnUpdate()
    {
        base.OnUpdate();
        var entity = selectedEntity;
        if (entity == lastSelection && refreshWait-- > 0) return;
        refreshWait = 30;
        lastSelection = entity;
        visible = UiActors.Role(EntityManager, entity) != "";
    }

    public override void OnWriteProperties(IJsonWriter writer)
    {
        writer.PropertyName("label");
        writer.Write("Supply Chain");
    }

    private void OpenSelected() => editor.Open(selectedEntity);
}

public sealed partial class UiEditor : UISystemBase
{
    internal const string Group = "Cargo3Briar";
    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        MaxDepth = 12
    };

    private SelectedInfoUISystem selected = null!;
    private NameSystem names = null!;
    private CityConfigurationSystem city = null!;
    private ValueBinding<string> page = null!;
    private ValueBinding<string> policyPage = null!;
    private PolicyPreview? policyPreview;
    private CityPolicyReset? resetCityPreview;
    private Func<string>? policyCommand;
    private Entity copySource;
    private Entity publishedSelection;
    private string policyNote = "";
    private string[] policyFiles = Array.Empty<string>();
    private bool policyOpen;
    private bool policyFilesLoaded;
    private bool publishedFileOption;
    private Entity building;
    private string role = "";
    private string goods = "";
    private string[] ownGoods = Array.Empty<string>();
    private string note = "";
    private string pick = "";
    private Entity lastCandidateSelection;
    private UiPartner? candidate;
    private int revision;
    private int worldSequence;
    private PolicyPanelRequest policyPanelRequest;
    private MapFocusRequest? mapFocusRequest;

    private enum PolicyPanelRequest { None, Open, Close }

    protected override void OnCreate()
    {
        base.OnCreate();
        selected = World.GetOrCreateSystemManaged<SelectedInfoUISystem>();
        names = World.GetOrCreateSystemManaged<NameSystem>();
        city = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
        page = new ValueBinding<string>(Group, "page", "{}");
        policyPage = new ValueBinding<string>(Group, "policyPage", "{}");
        AddBinding(page);
        AddBinding(policyPage);
        AddBinding(new TriggerBinding<string>(Group, "sectionRendered", version =>
            DiagnosticStages.Mark("UI_SECTION_RENDERED", $"ui={version}")));
        AddBinding(new TriggerBinding(Group, "useSelection", () => Open(selected.selectedEntity)));
        AddBinding(new TriggerBinding(Group, "close", Close));
        AddBinding(new TriggerBinding(Group, "refreshStock", RefreshStock));
        AddBinding(new TriggerBinding<string>(Group, "goods", SelectGoods));
        AddBinding(new TriggerBinding<string>(Group, "save", Save));
        AddBinding(new TriggerBinding<string>(Group, "saveBatch", SaveBatch));
        AddBinding(new TriggerBinding<string>(Group, "saveScoped", SaveScoped));
        AddBinding(new TriggerBinding<string>(Group, "clear", Clear));
        AddBinding(new TriggerBinding<string>(Group, "clearBuilding", ClearBuilding));
        AddBinding(new TriggerBinding<string>(Group, "pick", Pick));
        AddBinding(new TriggerBinding<string>(Group, "focusMap", QueueMapFocus));
        RegisterPartnerWarnings();
        AddBinding(new TriggerBinding(Group, "policyOpen", () => policyPanelRequest = PolicyPanelRequest.Open));
        AddBinding(new TriggerBinding(Group, "policyClose", () => policyPanelRequest = PolicyPanelRequest.Close));
        AddBinding(new TriggerBinding(Group, "policyBrowse", BrowsePolicyFiles));
        AddBinding(new TriggerBinding<string>(Group, "policyExport", ExportPolicy));
        AddBinding(new TriggerBinding<string>(Group, "policyPreview", PreviewPolicy));
        AddBinding(new TriggerBinding<string>(Group, "policyApply", ApplyPolicy));
        AddBinding(new TriggerBinding(Group, "policyCopy", CopyPolicy));
        AddBinding(new TriggerBinding<string>(Group, "policyPaste", PreviewPaste));
        AddBinding(new TriggerBinding(Group, "policyResetPreview", PreviewResetCity));
        AddBinding(new TriggerBinding(Group, "policyResetCancel", () => PolicyCommand(() => "")));
        AddBinding(new TriggerBinding<string>(Group, "policyResetApply", ApplyResetCity));
        AddBinding(new TriggerBinding<string>(Group, "policySteering", SetSteering));
        RegisterDistrictPolicy();
        RegisterBuildingCopy();
    }

    internal void Open(Entity entity)
    {
        var property = UiActors.Property(EntityManager, entity);
        var kind = UiActors.Role(EntityManager, property);
        if (kind == "District")
        {
            QueueDistrictOpen(property);
            return;
        }
        if (kind == "")
        {
            Close();
            return;
        }
        ClosePolicyTools();
        if (districtOpen) ResetDistrictPolicy();
        if (buildingCopyOpen) ResetBuildingCopy();
        building = property;
        mapFocusRequest = null;
        role = kind;
        ownGoods = UiActors.Goods(EntityManager, building, role);
        goods = ownGoods.Length == 0 ? "" : ownGoods[0];
        pick = "";
        candidate = null;
        note = "";
        Advance();
    }

    internal void Close()
    {
        building = Entity.Null;
        mapFocusRequest = null;
        candidate = null;
        pick = "";
        page?.Update("{}");
    }

    protected override void OnUpdate()
    {
        base.OnUpdate();
        UpdatePolicyPanel();
        UpdateMapFocus();
        UpdateDistrictPolicy();
        UpdateBuildingCopy();
        if (building == Entity.Null) return;
        if (!UiActors.Exists(EntityManager, building))
        {
            Close();
            return;
        }

        if (pick.Length == 0) return;
        var choice = selected.selectedEntity;
        if (choice == lastCandidateSelection) return;
        lastCandidateSelection = choice;

        var property = UiActors.Property(EntityManager, choice);
        if (pick == "district" && UiActors.Exists(EntityManager, property) &&
            !EntityManager.HasComponent<District>(property) && EntityManager.HasComponent<CurrentDistrict>(property))
            property = EntityManager.GetComponentData<CurrentDistrict>(property).m_District;

        candidate = IsPartner(property, pick == "district") ? ToPartner(property) : null;
        Publish(false);
    }

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        base.OnGamePreload(purpose, mode);
        worldSequence++;
        Close();
        copySource = Entity.Null;
        ClosePolicyTools();
        ResetDistrictPolicy();
        ResetBuildingCopy();
    }

    private void UpdatePolicyPanel()
    {
        // ValueBinding.Update can send an event to CoHTML immediately. Publish a
        // panel transition here after its mouse callback has returned.
        var request = policyPanelRequest;
        policyPanelRequest = PolicyPanelRequest.None;
        if (request == PolicyPanelRequest.Close)
        {
            ClosePolicyTools();
            return;
        }
        if (request == PolicyPanelRequest.Open)
        {
            pick = "";
            candidate = null;
            policyPreview = null;
            resetCityPreview = null;
            policyOpen = true;
            policyNote = "";
            DiagnosticStages.Mark("UI_POLICY_OPEN_BEGIN", $"building={building}");
            if (TryPublishPolicy())
                DiagnosticStages.Mark("UI_POLICY_OPEN_PUBLISHED");
            return;
        }

        if (!policyOpen) return;
        if (policyCommand is { } command)
        {
            policyCommand = null;
            policyPreview = null;
            resetCityPreview = null;
            int previousRevision = BriarRuntime.PolicyRevision;
            try { policyNote = command(); }
            catch (Exception error) { policyNote = error.Message; }
            TryPublishPolicy();
            if (previousRevision != BriarRuntime.PolicyRevision && UiActors.Exists(EntityManager, building))
                Advance();
            return;
        }
        if (publishedSelection != selected.selectedEntity || publishedFileOption != PolicyFileToolsEnabled)
            TryPublishPolicy();
    }

    private void ClosePolicyTools()
    {
        policyPanelRequest = PolicyPanelRequest.None;
        policyOpen = false;
        policyPreview = null;
        resetCityPreview = null;
        policyCommand = null;
        policyFilesLoaded = false;
        policyFiles = Array.Empty<string>();
        policyPage?.Update("{}");
    }

    private static bool PolicyFileToolsEnabled => UiRegistration.Options?.PolicyFileTools == true;

    private static void RequirePolicyFileTools()
    {
        if (!PolicyFileToolsEnabled)
            throw new InvalidOperationException("Enable Export/Import Policies in Cargo 3 Options.");
    }

    private void BrowsePolicyFiles() => PolicyCommand(() =>
    {
        RequirePolicyFileTools();
        policyFiles = BriarRuntime.PolicyFiles();
        policyFilesLoaded = true;
        return "";
    });

    private void ExportPolicy(string scope)
    {
        var selection = SelectedProperty();
        PolicyCommand(() =>
        {
            RequirePolicyFileTools();
            var exported = BriarRuntime.ExportPolicy(selection, scope);
            policyFiles = BriarRuntime.PolicyFiles();
            policyFilesLoaded = true;
            return $"Exported {exported}.";
        });
    }

    private void PreviewPolicy(string filename) => PolicyCommand(() =>
    {
        RequirePolicyFileTools();
        policyPreview = BriarRuntime.PreviewPolicy(filename);
        return "";
    });

    private void ApplyPolicy(string command)
    {
        if (command == null || command.Length > 90) return;
        var parts = command.Split('|');
        if (parts.Length != 2 || parts[0] is not ("keep" or "overwrite" or "keep+options" or "overwrite+options")) return;
        var preview = policyPreview;
        PolicyCommand(() =>
        {
            if (preview == null || preview.Token != parts[1])
                throw new InvalidOperationException("Preview the policies again.");
            bool transferOptions = parts[0].EndsWith("+options", StringComparison.Ordinal);
            if (preview.Kind == "file")
                RequirePolicyFileTools();
            else if (transferOptions)
                throw new InvalidOperationException("A building policy copy cannot change game options.");
            int count = BriarRuntime.ApplyPolicy(preview, parts[0].StartsWith("overwrite", StringComparison.Ordinal),
                transferOptions);
            return BriarRuntime.IsExportReplay
                ? $"Applied {count} rules for this test run."
                : $"Applied {count} rules. Save the game to keep them.";
        });
    }

    private void PreviewResetCity() => PolicyCommand(() =>
    {
        resetCityPreview = BriarRuntime.PreviewCityReset(city.cityName);
        return "";
    });

    private void ApplyResetCity(string token)
    {
        var preview = resetCityPreview;
        PolicyCommand(() =>
        {
            string backup = BriarRuntime.ResetCityPolicies(preview, token);
            if (policyFilesLoaded && PolicyFileToolsEnabled)
                policyFiles = BriarRuntime.PolicyFiles();
            return BriarRuntime.IsExportReplay
                ? $"City policies reset for this test run. Backup saved as {backup}."
                : $"City policies reset. Backup saved as {backup}. Save the game to keep the reset.";
        });
    }

    private void SetSteering(string value) => PolicyCommand(() =>
    {
        if (value is not ("pause" or "resume") || !BriarRuntime.TrySetSteeringPaused(value == "pause"))
            throw new InvalidOperationException("Load a city first.");
        return value == "pause" ? "Supply Chain Control paused." : "Supply Chain Control resumed.";
    });

    private void CopyPolicy()
    {
        var source = SelectedProperty();
        PolicyCommand(() =>
        {
            if (UiActors.Role(EntityManager, source) is "" or "District")
                throw new InvalidOperationException("Select a business as the copy source.");
            copySource = source;
            return "";
        });
    }

    private void PreviewPaste(string request)
    {
        var source = copySource;
        var destination = SelectedProperty();
        PolicyCommand(() =>
        {
            if (request == null || request.Length > 256)
                throw new InvalidOperationException("Select a destination and resource.");
            var parts = request.Split('|');
            if (parts.Length != 5 || !BriarRuntime.TryGoods(parts[1], out _))
                throw new InvalidOperationException("Select a destination and resource.");
            var roles = parts[2].Length == 0 ? Array.Empty<string>() : parts[2].Split(',');
            policyPreview = BriarRuntime.PreviewCopy(source, destination, parts[0], parts[1], roles, parts[3], parts[4]);
            return "";
        });
    }

    private Entity SelectedProperty() => UiActors.Property(EntityManager, selected.selectedEntity);

    private void PolicyCommand(Func<string> command)
    {
        if (policyOpen)
            policyCommand = command;
    }

    private bool TryPublishPolicy()
    {
        try
        {
            PublishPolicy();
            return true;
        }
        catch (Exception error)
        {
            policyOpen = false;
            Mod.Log.Warn($"Cargo 3 could not publish Policy tools: {error}");
            DiagnosticStages.Mark("UI_POLICY_PUBLISH_FAILED", error.Message);
            return false;
        }
    }

    private void PublishPolicy()
    {
        publishedFileOption = PolicyFileToolsEnabled;
        if (!publishedFileOption)
        {
            policyFiles = Array.Empty<string>();
            policyFilesLoaded = false;
            if (policyPreview?.Kind == "file") policyPreview = null;
        }
        publishedSelection = selected.selectedEntity;
        var selectedProperty = SelectedProperty();
        bool validDestination = UiActors.Exists(EntityManager, selectedProperty);
        bool validCopy = UiActors.Exists(EntityManager, copySource);
        var copiedRole = validCopy ? UiActors.Role(EntityManager, copySource) : "";
        var copiedGoods = validCopy ? UiActors.Goods(EntityManager, copySource, copiedRole) : Array.Empty<string>();
        policyPage.Update(JsonConvert.SerializeObject(new
        {
            open = true,
            folder = publishedFileOption ? BriarRuntime.ExchangeFolder : "",
            files = policyFiles,
            policyToolsEnabled = publishedFileOption,
            steeringPaused = BriarRuntime.SteeringPaused,
            steeringAvailable = BriarRuntime.HasLoadedProfile,
            preview = policyPreview,
            resetCity = resetCityPreview,
            replay = BriarRuntime.IsExportReplay,
            copySource = validCopy ? names.GetRenderedLabelName(copySource) : "",
            copiedId = validCopy ? Id(copySource) : "",
            copiedRole,
            copyGoods = copiedGoods,
            copyBuyGoods = copiedGoods.Where(good => BriarRuntime.HasSavedPurchaseRule(copySource, good)).ToArray(),
            selectedId = validDestination ? Id(selectedProperty) : "",
            selectedName = validDestination ? names.GetRenderedLabelName(selectedProperty) : "",
            selectedDistrict = validDestination ? EntityManager.HasComponent<District>(selectedProperty)
                ? names.GetRenderedLabelName(selectedProperty) : DistrictLabel(selectedProperty) : "",
            message = policyNote
        }, JsonSettings));
    }

    private void SelectGoods(string value)
    {
        if (!UiActors.Exists(EntityManager, building) || Array.IndexOf(ownGoods, value) < 0) return;
        goods = value;
        note = "";
        pick = "";
        candidate = null;
        Advance();
    }

    private void Save(string json)
    {
        if (!UiActors.Exists(EntityManager, building) || goods.Length == 0 || json == null || json.Length > 180_000)
            return;

        var request = ParseRequest(json);
        if (request?.Rule == null) return;
        var rule = request.Rule;
        if (rule.BuyMode == 4 && (role != "Cargo" || ownGoods.Length < 2) &&
            !BriarRuntime.ExistingPurchaseStop(building, goods))
        {
            Reject("No buying can only be set on cargo terminals handling several resources.");
            return;
        }
        if (role is not ("Cargo" or "Warehouse"))
        {
            rule.BuyDeniedPartners = rule.SellDeniedPartners = null;
            rule.BuyDeniedDistricts = rule.SellDeniedDistricts = null;
        }
        if (rule.BuyMode is < 0 or > 6 || rule.SellMode is < 0 or > 6 ||
            rule.BuySource is < 0 or > 2 || rule.SellConsumerMode is < 0 or > 2 ||
            rule.PreferredWaitMinutes is < 0 or > 1440 ||
            rule.MinKg < 0 || rule.TargetKg < rule.MinKg || (rule.MaxKg != 0 && rule.MaxKg < rule.TargetKg) ||
            rule.SellStartKg < 0 || rule.ReserveKg < 0 || rule.MinOrderKg < 0 || rule.MaxOrderKg < 0 ||
            (rule.MaxOrderKg != 0 && rule.MaxOrderKg < rule.MinOrderKg) ||
            !ValidatePartners(rule.BuyPartners, false) || !ValidatePartners(rule.SellPartners, false) ||
            !ValidatePartners(rule.BuyDistricts, true) || !ValidatePartners(rule.SellDistricts, true) ||
            rule.BuyDeniedPartners != null && !ValidatePartners(rule.BuyDeniedPartners, false) ||
            rule.SellDeniedPartners != null && !ValidatePartners(rule.SellDeniedPartners, false) ||
            rule.BuyDeniedDistricts != null && !ValidatePartners(rule.BuyDeniedDistricts, true) ||
            rule.SellDeniedDistricts != null && !ValidatePartners(rule.SellDeniedDistricts, true))
        {
            Reject("Check the stock levels, order limits and trading partners.");
            return;
        }
        if (!HasTargets(rule.BuyMode, rule.BuyPartners, rule.BuyDistricts) ||
            !HasTargets(rule.SellMode, rule.SellPartners, rule.SellDistricts))
        {
            Reject("Select at least one trading partner or district, or disable buying or selling for that rule.");
            return;
        }

        if (!BriarRuntime.Write(building, goods, rule, out note))
        {
            Publish(false);
            return;
        }
        pick = "";
        candidate = null;
        Advance();
    }

    private void Clear(string json)
    {
        if (goods.Length == 0 || !UiActors.Exists(EntityManager, building) ||
            json == null || json.Length > 1024 || ParseRequest(json) == null) return;
        if (!BriarRuntime.Clear(building, goods, out note))
        {
            Publish(false);
            return;
        }
        pick = "";
        candidate = null;
        Advance();
    }

    private void ClearBuilding(string json)
    {
        if (!UiActors.Exists(EntityManager, building) ||
            json == null || json.Length > 1024 || ParseRequest(json) == null) return;
        if (!BriarRuntime.ClearBuilding(building, out note))
        {
            Publish(false);
            return;
        }
        pick = "";
        candidate = null;
        Advance();
    }

    private void SaveBatch(string json) => SaveSelectedRules(json, scoped: false);

    private void SaveScoped(string json) => SaveSelectedRules(json, scoped: true);

    private void SaveSelectedRules(string json, bool scoped)
    {
        if ((scoped ? !UiActors.TradingRoles.Contains(role) : role != "Cargo") ||
            !UiActors.Exists(EntityManager, building) || json == null || json.Length > 180_000)
            return;

        BatchSaveRequest? request;
        UiPolicyPatch? patch;
        try
        {
            request = JsonConvert.DeserializeObject<BatchSaveRequest>(json, JsonSettings);
            patch = UiPolicyPatch.Parse(request?.Patch, JsonSerializer.Create(JsonSettings));
        }
        catch (JsonException)
        {
            Reject("Could not read the selected resource changes.");
            return;
        }

        if (request == null || request.Owner != Id(building) || request.Revision != revision ||
            request.WorldSequence != worldSequence)
        {
            Reject("Reopen Supply Control to edit the current building.");
            return;
        }

        var resources = request.Goods;
        if (resources == null || resources.Length < (scoped ? 1 : 2) || resources.Length > ownGoods.Length ||
            resources.Distinct(StringComparer.Ordinal).Count() != resources.Length ||
            resources.Any(resource => Array.IndexOf(ownGoods, resource) < 0))
        {
            Reject(scoped ? "Select at least one resource for this building." : "Mark at least two different resources at this terminal.");
            return;
        }
        if (patch == null || !patch.PartnerLists.All(list => ValidatePartners(list, false)) ||
            !patch.DistrictLists.All(list => ValidatePartners(list, true)))
        {
            Reject("Check the policy changes and selected trading partners.");
            return;
        }
        if (scoped && !ValidateScopedEdit(request.Scope, resources, patch))
            return;
        if (!scoped && patch.StockOverride != null)
            return;

        bool saved = scoped ? BriarRuntime.WriteScoped(building, resources, patch, out note) :
            BriarRuntime.WriteBatch(building, resources, patch, out note);
        if (!saved)
        {
            Publish(false);
            return;
        }
        pick = "";
        candidate = null;
        Advance();
    }

    private bool ValidateScopedEdit(string scope, string[] resources, UiPolicyPatch patch)
    {
        bool storage = role is "Cargo" or "Warehouse";
        bool trade = scope == "trade" && !patch.ChangesStock && (patch.ChangesBuy || patch.ChangesSell);
        bool inventory = scope == "inventory" && !patch.ChangesBuy && !patch.ChangesSell &&
            (storage ? patch.ChangesStorageStock && patch.StockOverride == null :
                patch.StockOverride != null && !patch.ChangesStorageStock);
        if (!trade && !inventory)
        {
            Reject("Save the changes from the current Trade or Inventory tab.");
            return false;
        }
        if (trade && patch.BuyMode == 4 && (role != "Cargo" || ownGoods.Length < 2) &&
            resources.Any(resource => !BriarRuntime.ExistingPurchaseStop(building, resource)))
        {
            Reject("No buying can only be set on cargo terminals handling several resources.");
            return false;
        }
        if (trade && !storage && (patch.BuyDeniedPartners != null || patch.SellDeniedPartners != null ||
            patch.BuyDeniedDistricts != null || patch.SellDeniedDistricts != null))
        {
            Reject("Exclusion lists are available for cargo terminals and warehouses.");
            return false;
        }
        if (inventory && storage && (!patch.MinKg.HasValue || !patch.TargetKg.HasValue || !patch.MaxKg.HasValue) &&
            resources.Any(resource => !BriarRuntime.HasConfiguredStockRule(building, resource)))
        {
            Reject("Enter Start, Target and Max for each new inventory rule.");
            return false;
        }
        return true;
    }

    private SaveRequest? ParseRequest(string json)
    {
        SaveRequest? request;
        try { request = JsonConvert.DeserializeObject<SaveRequest>(json, JsonSettings); }
        catch (JsonException)
        {
            Reject("Could not read the policy.");
            return null;
        }
        return request != null && request.Owner == Id(building) && request.Goods == goods && request.Revision == revision
            ? request
            : null;
    }

    private void Pick(string value)
    {
        if (value is not ("" or "building" or "district") || !UiActors.Exists(EntityManager, building)) return;
        pick = value;
        lastCandidateSelection = selected.selectedEntity;
        candidate = null;
        Publish(false);
    }

    private void QueueMapFocus(string json)
    {
        if (json == null || json.Length > 256) return;
        try { mapFocusRequest = JsonConvert.DeserializeObject<MapFocusRequest>(json, JsonSettings); }
        catch (JsonException) { }
    }

    private void UpdateMapFocus()
    {
        var request = mapFocusRequest;
        if (request == null) return;
        mapFocusRequest = null;
        if (request.WorldSequence != worldSequence || request.Owner != Id(building) ||
            !UiActors.Exists(EntityManager, building) || string.IsNullOrEmpty(request.Target) ||
            !TryEntity(request.Target, out var target) || !IsPartner(target, request.District))
            return;
        int interpolationIndex = -1;
        if (!SelectedInfoUISystem.TryGetPosition(target, EntityManager, ref interpolationIndex, out _, out _, out _, out _, true))
            return;

        // Use the game's focus behavior without changing the selected building or map picker.
        var camera = World.GetExistingSystemManaged<CameraUpdateSystem>();
        var orbit = camera?.orbitCameraController;
        var active = camera?.activeCameraController;
        if (camera == null || orbit == null || active == null ||
            (ReferenceEquals(active, orbit) && orbit.followedEntity == target))
            return;
        orbit.followedEntity = target;
        orbit.TryMatchPosition(active);
        camera.activeCameraController = orbit;
    }

    private void Reject(string text)
    {
        note = text;
        Publish(false);
    }

    private void Advance()
    {
        revision++;
        Publish(true);
    }

    private void RefreshStock()
    {
        if (role is "Cargo" or "Warehouse" && UiActors.Exists(EntityManager, building))
            Publish(true);
    }

    private void Publish(bool includeRule)
    {
        var rule = goods.Length > 0 && includeRule ? BriarRuntime.Read(building, goods) : null;
        bool storage = role is "Cargo" or "Warehouse";
        var owner = ToCopyPartner(building);
        page.Update(JsonConvert.SerializeObject(new
        {
            id = owner.Id,
            name = owner.Name,
            address = owner.Address,
            role,
            district = DistrictLabel(building),
            ownGoods,
            goodsOverview = includeRule ? BriarRuntime.Overview(building, ownGoods) : null,
            inventory = includeRule && storage ? Inventory() : null,
            goods,
            rule,
            hasRule = includeRule,
            applied = BriarRuntime.IsReady && DiagnosticStages.TradeGateEnabled && (UiRegistration.Options?.AppliesTo(role) ?? true),
            partnerWaitMinutes = UiRegistration.Options?.PartnerWaitMinutes ?? UiOptions.CentralPartnerWaitDefault,
            worldSequence,
            revision,
            pick,
            candidate,
            note
        }, JsonSettings));
    }

    private object? Inventory()
    {
        var actor = role == "Cargo" ? building : UiActors.Company(EntityManager, building);
        if (!UiActors.Exists(EntityManager, actor) || !EntityManager.HasBuffer<Resources>(actor))
            return null;

        var amounts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in EntityManager.GetBuffer<Resources>(actor, true))
        {
            if (row.m_Resource is Resource.NoResource or Resource.Money || UiActors.IsMail(row.m_Resource) || row.m_Amount <= 0)
                continue;
            string resource = row.m_Resource.ToString();
            amounts.TryGetValue(resource, out long prior);
            amounts[resource] = prior + row.m_Amount;
        }
        return amounts.Select(row => new { goods = row.Key, kilograms = row.Value }).ToArray();
    }

    private string DistrictLabel(Entity property)
    {
        if (!EntityManager.HasComponent<CurrentDistrict>(property)) return "";
        var district = EntityManager.GetComponentData<CurrentDistrict>(property).m_District;
        return UiActors.Exists(EntityManager, district) ? names.GetRenderedLabelName(district) ?? "" : "";
    }

    private bool ValidatePartners(UiPartner[]? partners, bool district)
    {
        if (partners == null || partners.Length > 1024) return false;
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var partner in partners)
        {
            if (partner == null || string.IsNullOrEmpty(partner.Id) || !seen.Add(partner.Id) || partner.Priority is < 1 or > 1024)
                return false;
            // MakeTiers verifies that a saved, unresolved key came from this same rule.
            if (partner.Id.Length > 1 && partner.Id[0] == '~') continue;
            if (!TryEntity(partner.Id, out var entity)) return false;
            // Existing references can be left visible even if the building has disappeared.
            if (!UiActors.Exists(EntityManager, entity)) continue;
            if (!IsPartner(entity, district)) return false;
            partner.Name = names.GetRenderedLabelName(entity) ?? partner.Id;
        }
        return true;
    }

    private static bool HasTargets(int mode, UiPartner[] partners, UiPartner[] districts) => mode switch
    {
        1 => partners.Length > 0 || districts.Length > 0,
        2 => partners.Length > 0,
        3 => districts.Length > 0,
        _ => true
    };

    private bool IsPartner(Entity entity, bool district)
    {
        if (entity == building || !UiActors.Exists(EntityManager, entity)) return false;
        if (district) return EntityManager.HasComponent<District>(entity);
        return UiActors.Role(EntityManager, entity) is not ("" or "District");
    }

    private UiPartner ToPartner(Entity entity) => new()
    {
        Id = Id(entity),
        Name = names.GetRenderedLabelName(entity) ?? Id(entity)
    };

    private UiPartner ToCopyPartner(Entity entity)
    {
        var company = UiActors.Company(EntityManager, entity);
        string? companyName = company == Entity.Null ? null : names.GetRenderedLabelName(company);
        var partner = ToPartner(entity);
        if (!string.IsNullOrWhiteSpace(companyName) && !IsCopyAssetName(companyName))
            partner.Name = companyName;
        partner.Address = DistrictLabel(entity);
        if (EntityManager.HasComponent<Building>(entity) &&
            BuildingUtils.GetAddress(EntityManager, entity, out Entity road, out int number) &&
            road != Entity.Null && names.GetRenderedLabelName(road) is { Length: > 0 } street && !IsCopyAssetName(street))
            partner.Address = number > 0 ? $"{number} {street}" : street;
        return partner;
    }

    private static bool IsCopyAssetName(string name) =>
        name.StartsWith("Assets.NAME[", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Assets.NAME.", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Assets.NAME", StringComparison.OrdinalIgnoreCase);

    private static string Id(Entity entity) =>
        entity.Index.ToString(CultureInfo.InvariantCulture) + ":" + entity.Version.ToString(CultureInfo.InvariantCulture);

    private static bool TryEntity(string identity, out Entity entity)
    {
        entity = Entity.Null;
        int separator = identity.IndexOf(':');
        if (separator <= 0 ||
            !int.TryParse(identity.Substring(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            !int.TryParse(identity.Substring(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int version) ||
            index <= 0 || version <= 0)
            return false;
        entity = new Entity { Index = index, Version = version };
        return true;
    }

    private sealed class SaveRequest
    {
        public string Owner { get; set; } = "";
        public string Goods { get; set; } = "";
        public int Revision { get; set; }
        public UiPolicyEdit? Rule { get; set; }
    }

    private sealed class BatchSaveRequest
    {
        public string Owner { get; set; } = "";
        public string Scope { get; set; } = "";
        public string[]? Goods { get; set; }
        public int? WorldSequence { get; set; }
        public int? Revision { get; set; }
        public JObject? Patch { get; set; }
    }

    private sealed class MapFocusRequest
    {
        public string Owner { get; set; } = "";
        public string Target { get; set; } = "";
        public int? WorldSequence { get; set; }
        public bool District { get; set; }
    }
}
