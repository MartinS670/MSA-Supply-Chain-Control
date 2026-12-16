#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.UI.Binding;
using Game.Areas;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;

namespace Cargo3.Briar;

public sealed partial class UiEditor
{
    private EntityQuery districtPolicyAreas;
    private EntityQuery districtPolicyBuildings;
    private ValueBinding<string> districtPage = null!;
    private Action? districtCommand;
    private string? pendingDistrictSearch;
    private bool districtOpen;
    private Entity districtOwner;
    private int districtSession;
    private int districtRevision;
    private int districtSaveCount;
    private UiPartner[] districtChoices = Array.Empty<UiPartner>();
    private DistrictPolicyRowView[] districtRows = Array.Empty<DistrictPolicyRowView>();
    private string districtNote = "";
    private string districtPickSide = "";
    private Entity districtLastSelection;
    private UiPartner? districtMapPartner;
    private int districtMapNumber;
    private string districtSearchQuery = "";
    private string districtSearchSide = "";
    private UiPartner[] districtSearchResults = Array.Empty<UiPartner>();
    private (Entity Entity, UiPartner Partner, string Aliases)[]? tradingBuildingIndex;

    private sealed class DistrictSearch
    {
        public string Side { get; set; } = "";
        public string Query { get; set; } = "";
    }

    private sealed class DistrictSave
    {
        public string District { get; set; } = "";
        public int Session { get; set; }
        public int Revision { get; set; }
        public DistrictPolicyRowView[]? Rows { get; set; }
    }

    private void RegisterDistrictPolicy()
    {
        districtPolicyAreas = GetEntityQuery(ComponentType.ReadOnly<District>());
        districtPolicyBuildings = GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>() },
            None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>() }
        });
        districtPage = new ValueBinding<string>(Group, "districtPage", "{}");
        AddBinding(districtPage);
        AddBinding(new TriggerBinding(Group, "districtOpen", () => QueueDistrictOpen(SelectedProperty())));
        AddBinding(new TriggerBinding(Group, "districtClose", () => districtCommand = ResetDistrictPolicy));
        AddBinding(new TriggerBinding<string>(Group, "districtSelect", id => QueueDistrictCommand(() =>
        {
            if (id != null && id.Length <= 40 && TryEntity(id, out var district))
                SelectDistrictPolicy(district);
        })));
        AddBinding(new TriggerBinding<string>(Group, "districtMap", side => QueueDistrictCommand(() => StartDistrictMapPick(side))));
        AddBinding(new TriggerBinding(Group, "districtUseSelected", () => QueueDistrictCommand(AddSelectedDistrictPartner)));
        AddBinding(new TriggerBinding<string>(Group, "districtSearch", json =>
        {
            if (districtOpen && json != null && json.Length <= 420)
                pendingDistrictSearch = json;
        }));
        AddBinding(new TriggerBinding<string>(Group, "districtSave", json => QueueDistrictCommand(() => SaveDistrictPolicy(json))));
        RegisterDistrictCopy();
    }

    private void QueueDistrictCommand(Action action)
    {
        if (districtOpen)
            districtCommand = action;
    }

    private void QueueDistrictOpen(Entity selection, string? copyDirection = null)
    {
        string requestedResource = goods;
        districtCommand = () =>
        {
            ResetDistrictPolicy();
            ResetBuildingCopy();
            ClosePolicyTools();
            Close();
            districtOpen = true;
            using var areas = districtPolicyAreas.ToEntityArray(Allocator.Temp);
            var choices = new List<UiPartner>();
            foreach (var area in areas)
                if (UiActors.Exists(EntityManager, area))
                    choices.Add(ToPartner(area));
            districtChoices = choices.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();

            if (copyDirection != null)
            {
                OpenDistrictCopy(selection, requestedResource, copyDirection);
                return;
            }
            if (UiActors.Exists(EntityManager, selection) && !EntityManager.HasComponent<District>(selection)
                && EntityManager.HasComponent<CurrentDistrict>(selection))
                selection = EntityManager.GetComponentData<CurrentDistrict>(selection).m_District;
            if (districtChoices.Any(item => item.Id == Id(selection)))
                SelectDistrictPolicy(selection);
            else
                PublishDistrictPolicy();
        };
    }

    private void ResetDistrictPolicy()
    {
        districtOpen = false;
        districtCommand = null;
        pendingDistrictSearch = null;
        pendingDistrictCopySearch = null;
        districtCopy = null;
        districtOwner = Entity.Null;
        districtSession++;
        districtSaveCount = 0;
        districtRows = Array.Empty<DistrictPolicyRowView>();
        districtChoices = Array.Empty<UiPartner>();
        districtNote = "";
        districtPickSide = "";
        districtMapPartner = null;
        districtSearchQuery = districtSearchSide = "";
        districtSearchResults = Array.Empty<UiPartner>();
        tradingBuildingIndex = null;
        districtPage?.Update("{}");
    }

    private void UpdateDistrictPolicy()
    {
        var command = districtCommand;
        var search = pendingDistrictSearch;
        var copySearch = pendingDistrictCopySearch;
        districtCommand = null;
        pendingDistrictSearch = null;
        pendingDistrictCopySearch = null;
        if (command != null || search != null || copySearch != null)
        {
            try
            {
                if (command != null) command();
                else if (districtCopy is { } copy && copySearch != null) SearchDistrictCopy(copy, copySearch);
                else if (districtOpen && search != null) RunDistrictSearch(search);
            }
            catch (Exception error)
            {
                Mod.Log.Warn($"Cargo 3 district policy: {error}");
                districtNote = error is InvalidOperationException ? error.Message : "Could not update the district policy.";
                if (districtOpen) PublishDistrictPolicy();
            }
        }

        if (!districtOpen) return;
        if (districtCopy is { } activeCopy)
        {
            UpdateDistrictCopy(activeCopy);
            return;
        }
        if (districtPickSide.Length == 0) return;
        if (selected.selectedEntity != districtLastSelection) AddSelectedDistrictPartner();
    }

    private void AddSelectedDistrictPartner()
    {
        if (districtPickSide.Length == 0) return;
        districtLastSelection = selected.selectedEntity;
        var property = SelectedProperty();
        if (UiActors.Role(EntityManager, property) is "" or "District") return;
        districtMapPartner = ToPartner(property);
        districtMapNumber++;
        PublishDistrictPolicy();
    }

    private void SelectDistrictPolicy(Entity district)
    {
        if (!UiActors.Exists(EntityManager, district) || !EntityManager.HasComponent<District>(district))
            throw new InvalidOperationException("Select an existing district.");
        if (!BriarRuntime.HasLoadedProfile)
            throw new InvalidOperationException("Load a city first.");
        districtRows = BriarRuntime.ReadDistrictPolicy(district);
        districtOwner = district;
        districtRevision = BriarRuntime.PolicyRevision;
        districtNote = "";
        districtPickSide = "";
        districtMapPartner = null;
        PublishDistrictPolicy();
    }

    private void StartDistrictMapPick(string side)
    {
        if (side is not ("" or "buy" or "sell")) return;
        districtPickSide = side;
        districtLastSelection = selected.selectedEntity;
        districtMapPartner = null;
        if (districtOpen) PublishDistrictPolicy();
    }

    private void RunDistrictSearch(string json)
    {
        if (json == null || json.Length > 420) return;
        var request = JsonConvert.DeserializeObject<DistrictSearch>(json, JsonSettings);
        if (request?.Side is not ("buy" or "sell") || request.Query == null || request.Query.Length > 100) return;
        districtSearchSide = request.Side;
        districtSearchQuery = request.Query;
        districtSearchResults = SearchTradingBuildings(request.Query);
        PublishDistrictPolicy();
    }

    private UiPartner[] SearchTradingBuildings(string query, Func<Entity, bool>? filter = null)
    {
        query = query.Trim();
        if (query.Length < 2) return Array.Empty<UiPartner>();
        if (tradingBuildingIndex == null)
        {
            using var entities = districtPolicyBuildings.ToEntityArray(Allocator.Temp);
            var entries = new List<(Entity Entity, UiPartner Partner, string Aliases)>();
            foreach (var entity in entities)
            {
                if (UiActors.Role(EntityManager, entity) is "" or "District") continue;
                var partner = ToCopyPartner(entity);
                string buildingName = names.GetRenderedLabelName(entity) ?? Id(entity);
                entries.Add((entity, partner, $"{partner.Name} {partner.Address} {buildingName} {DistrictLabel(entity)}"));
            }
            tradingBuildingIndex = entries.OrderBy(item => item.Partner.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        return tradingBuildingIndex.Where(item => item.Aliases.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 &&
                UiActors.Exists(EntityManager, item.Entity) && (filter == null || filter(item.Entity)))
            .Take(60).Select(item => item.Partner).ToArray();
    }

    private void SaveDistrictPolicy(string json)
    {
        if (json == null || json.Length > 500_000 || districtOwner == Entity.Null) return;
        var request = JsonConvert.DeserializeObject<DistrictSave>(json, JsonSettings);
        if (request == null || request.District != Id(districtOwner) || request.Session != districtSession ||
            request.Revision != districtRevision || request.Rows == null)
            throw new InvalidOperationException("Reopen the district policy before saving.");
        BriarRuntime.WriteDistrictPolicy(districtOwner, request.Revision, request.Rows);
        districtRows = BriarRuntime.ReadDistrictPolicy(districtOwner);
        districtRevision = BriarRuntime.PolicyRevision;
        districtSaveCount++;
        districtNote = BriarRuntime.IsExportReplay
            ? "District policy updated for this test run."
            : "District policy updated. Save the game to keep it.";
        PublishDistrictPolicy();
    }

    private void PublishDistrictPolicy()
    {
        districtPage.Update(JsonConvert.SerializeObject(new
        {
            open = true,
            session = districtSession,
            district = districtOwner == Entity.Null ? "" : Id(districtOwner),
            districts = districtChoices,
            copy = districtCopy,
            goods = UiActors.Goods(EntityManager, districtOwner, "District")
                .Where(item => BriarRuntime.TryGoods(item, out var resource) && !UiActors.IsMail(resource)
                    && resource != Game.Economy.Resource.Garbage).ToArray(),
            rows = districtRows,
            revision = districtRevision,
            saved = districtSaveCount,
            search = new { side = districtSearchSide, query = districtSearchQuery, results = districtSearchResults },
            map = new { side = districtPickSide, number = districtMapNumber, partner = districtMapPartner },
            note = districtNote
        }, JsonSettings));
    }
}
