#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.UI.Binding;
using Game.Economy;
using Newtonsoft.Json;
using Unity.Entities;

namespace Cargo3.Briar;

public sealed partial class UiEditor
{
    private ValueBinding<string> buildingCopyPage = null!;
    private Action? buildingCopyCommand;
    private string? pendingBuildingCopySearch;
    private bool buildingCopyOpen;
    private Entity buildingCopySource;
    private readonly List<Entity> buildingCopyTargets = new();
    private Entity[]? originalCopyTargets;
    private Entity buildingCopySelection;
    private string buildingCopyGoods = "";
    private string[] buildingCopyResources = Array.Empty<string>();
    private string buildingCopyDirection = "both";
    private string buildingCopyPick = "";
    private string buildingCopyMessage = "";
    private string buildingCopySearchSide = "";
    private string buildingCopyQuery = "";
    private UiPartner[] buildingCopyMatches = Array.Empty<UiPartner>();
    private UiPolicyView? buildingCopyRule;
    private bool buildingCopyBuyAvailable;
    private bool buildingCopySellAvailable;
    private int buildingCopyRevision;
    private PolicyPreview? buildingCopyReview;

    private void RegisterBuildingCopy()
    {
        buildingCopyPage = new ValueBinding<string>(Group, "buildingCopyPage", "{}");
        AddBinding(buildingCopyPage);
        AddBinding(new TriggerBinding<string>(Group, "buildingCopyOpen", QueueBuildingCopyOpen));
        AddBinding(new TriggerBinding(Group, "buildingCopyClose", () => buildingCopyCommand = ResetBuildingCopy));
        AddBinding(new TriggerBinding<string>(Group, "buildingCopyGoods", resource => QueueBuildingCopy(() => ChooseCopyGoods(resource))));
        AddBinding(new TriggerBinding<string>(Group, "buildingCopyDirection", direction => QueueBuildingCopy(() => ChooseCopyDirection(direction))));
        AddBinding(new TriggerBinding<string>(Group, "buildingCopyMap", mode => QueueBuildingCopy(() => PickCopyBuilding(mode))));
        AddBinding(new TriggerBinding(Group, "buildingCopyCancelPick", () => QueueBuildingCopy(CancelCopyPick)));
        AddBinding(new TriggerBinding<string>(Group, "buildingCopyRemove", id => QueueBuildingCopy(() => RemoveCopyTarget(id))));
        AddBinding(new TriggerBinding<string>(Group, "buildingCopySearch", value =>
        {
            if (buildingCopyOpen && value != null && value.Length <= 160)
                pendingBuildingCopySearch = value;
        }));
        AddBinding(new TriggerBinding<string>(Group, "buildingCopySelected", QueueCopySelection));
        AddBinding(new TriggerBinding(Group, "buildingCopyCancel", () => QueueBuildingCopy(() =>
        {
            FinishCopyPick();
            buildingCopyTargets.Clear();
            buildingCopyReview = null;
            ClearCopySearch();
        })));
        AddBinding(new TriggerBinding<string>(Group, "buildingCopyApply", token =>
        {
            if (buildingCopyCommand == null && pendingBuildingCopySearch == null)
                QueueBuildingCopy(() => ApplyBuildingCopy(token));
        }));
    }

    private void QueueBuildingCopyOpen(string request)
    {
        if (request is not ("building" or "building|buy" or "building|sell" or "building|both" or "main")) return;
        bool local = request != "main";
        var source = local ? building : SelectedProperty();
        string resource = local ? goods : "";
        string direction = request == "building|buy" ? "buy" : request == "building|sell" ? "sell" : "both";
        buildingCopyCommand = () =>
        {
            if (!BriarRuntime.HasLoadedProfile)
                throw new InvalidOperationException("Load a city first.");
            ResetBuildingCopy();
            ResetDistrictPolicy();
            Close();
            ClosePolicyTools();
            buildingCopyOpen = true;
            buildingCopyDirection = direction;
            buildingCopyRevision = BriarRuntime.PolicyRevision;
            if (IsCopySource(source))
                SetCopySource(source, resource);
        };
    }

    private void QueueBuildingCopy(Action command)
    {
        if (buildingCopyOpen)
            buildingCopyCommand = command;
    }

    private void ResetBuildingCopy()
    {
        buildingCopyCommand = null;
        pendingBuildingCopySearch = null;
        buildingCopyOpen = false;
        buildingCopySource = Entity.Null;
        buildingCopyTargets.Clear();
        buildingCopySelection = Entity.Null;
        buildingCopyGoods = "";
        buildingCopyResources = Array.Empty<string>();
        buildingCopyDirection = "both";
        FinishCopyPick();
        buildingCopyMessage = "";
        buildingCopyRule = null;
        buildingCopyBuyAvailable = buildingCopySellAvailable = false;
        buildingCopyReview = null;
        ClearCopySearch();
        tradingBuildingIndex = null;
        buildingCopyPage?.Update("{}");
    }

    private void UpdateBuildingCopy()
    {
        var command = buildingCopyCommand;
        var search = pendingBuildingCopySearch;
        buildingCopyCommand = null;
        pendingBuildingCopySearch = null;
        if (command != null)
        {
            RunBuildingCopy(command);
            return;
        }
        if (!buildingCopyOpen) return;
        if (buildingCopyRevision != BriarRuntime.PolicyRevision)
        {
            buildingCopyRevision = BriarRuntime.PolicyRevision;
            RunBuildingCopy(() =>
            {
                RefreshCopySourceRule();
                RefreshBuildingCopyReview();
                buildingCopyMessage = "Trade rules changed. Review the copy again.";
            });
        }
        if (search != null)
        {
            RunBuildingCopy(() => SearchCopyBuildings(search));
            return;
        }
        if (buildingCopyPick.Length == 0 || buildingCopySelection == selected.selectedEntity)
            return;

        buildingCopySelection = selected.selectedEntity;
        Entity selection = SelectedProperty();
        if (selection != Entity.Null)
            RunBuildingCopy(() => ChooseCopyBuilding(buildingCopyPick, selection));
    }

    private void RunBuildingCopy(Action command)
    {
        buildingCopyMessage = "";
        try { command(); }
        catch (InvalidOperationException error) { buildingCopyMessage = error.Message; }
        catch (Exception error)
        {
            Mod.Log.Warn($"Cargo 3 building copy: {error}");
            buildingCopyMessage = "Could not update the copy. Review the selection again.";
        }
        if (buildingCopyOpen) PublishBuildingCopy();
    }

    private bool IsCopySource(Entity source) =>
        UiActors.Exists(EntityManager, source) && UiActors.TradingRoles.Contains(UiActors.Role(EntityManager, source));

    private void SetCopySource(Entity source, string requestedResource)
    {
        if (!IsCopySource(source))
            throw new InvalidOperationException("Select a business as the source.");
        if (buildingCopyTargets.Contains(source))
            throw new InvalidOperationException("Remove this building from the targets before using it as the source.");
        var resources = UiActors.Goods(EntityManager, source, UiActors.Role(EntityManager, source));
        if (resources.Length == 0)
            throw new InvalidOperationException("This building has no trade resources.");
        buildingCopySource = source;
        buildingCopyResources = resources;
        string resource = resources.Contains(requestedResource) ? requestedResource : resources.FirstOrDefault(value =>
            buildingCopyDirection == "both" ? BriarRuntime.HasCopyableTrade(source, value) :
                BriarRuntime.HasCopyableTradeSide(source, value, buildingCopyDirection == "buy")) ?? resources[0];
        ChooseCopyGoods(resource);
    }

    private void ChooseCopyGoods(string resource)
    {
        if (!buildingCopyResources.Contains(resource))
            throw new InvalidOperationException("Select a resource handled by the source building.");
        buildingCopyGoods = resource;
        FinishCopyPick();
        ClearCopySearch();
        RefreshCopySourceRule();
        RefreshBuildingCopyReview();
    }

    private void ChooseCopyDirection(string direction)
    {
        if (direction is not ("buy" or "sell" or "both")) return;
        buildingCopyDirection = direction;
        RefreshBuildingCopyReview();
    }

    private void RefreshCopySourceRule()
    {
        bool valid = IsCopySource(buildingCopySource);
        buildingCopyRule = valid ? BriarRuntime.ReadBuildingTradeCopy(buildingCopySource, buildingCopyGoods) : null;
        if (buildingCopyRule is { } view)
        {
            foreach (var partner in view.BuyPartners.Concat(view.SellPartners)
                .Concat(view.BuyDeniedPartners).Concat(view.SellDeniedPartners))
            {
                if (!TryEntity(partner.Id, out var entity) || !UiActors.Exists(EntityManager, entity)) continue;
                var location = ToCopyPartner(entity);
                partner.Address = location.Address;
                if (location.Name != location.Id && !string.IsNullOrWhiteSpace(location.Name) && !IsCopyAssetName(location.Name))
                    partner.Name = location.Name;
            }
        }
        buildingCopyBuyAvailable = valid && BriarRuntime.HasCopyableTradeSide(buildingCopySource, buildingCopyGoods, true);
        buildingCopySellAvailable = valid && BriarRuntime.HasCopyableTradeSide(buildingCopySource, buildingCopyGoods, false);
    }

    private bool HasSelectedSourceRule => buildingCopyDirection switch
    {
        "buy" => buildingCopyBuyAvailable,
        "sell" => buildingCopySellAvailable,
        _ => buildingCopyBuyAvailable || buildingCopySellAvailable
    };

    private bool IsCopyPhase(string mode) => mode is "source" or "target" ||
        mode.StartsWith("replace:", StringComparison.Ordinal) && TryEntity(mode.Substring(8), out var target) &&
        buildingCopyTargets.Contains(target);

    private void PickCopyBuilding(string mode)
    {
        if (mode == null) return;
        mode = mode.StartsWith("replace|", StringComparison.Ordinal) ? "replace:" + mode.Substring(8) : mode;
        if (mode.Length > 0 && !IsCopyPhase(mode)) return;
        FinishCopyPick();
        if (mode is "target") originalCopyTargets = buildingCopyTargets.ToArray();
        buildingCopySelection = selected.selectedEntity;
        buildingCopyPick = mode;
        ClearCopySearch();
        RefreshBuildingCopyReview();
    }

    private void FinishCopyPick()
    {
        buildingCopyPick = "";
        originalCopyTargets = null;
    }

    private void CancelCopyPick()
    {
        if (originalCopyTargets is { } original)
        {
            buildingCopyTargets.Clear();
            buildingCopyTargets.AddRange(original);
        }
        FinishCopyPick();
        ClearCopySearch();
        RefreshBuildingCopyReview();
    }

    private void SearchCopyBuildings(string value)
    {
        int separator = value.IndexOf('|');
        if (separator <= 0) return;
        string side = value.Substring(0, separator);
        if (!IsCopyPhase(side)) return;
        string query = value.Substring(separator + 1).Trim();
        if (query.Length > 100) return;
        if (buildingCopyPick.Length > 0)
        {
            FinishCopyPick();
            RefreshBuildingCopyReview();
        }
        buildingCopySearchSide = side;
        buildingCopyQuery = query;
        buildingCopyMatches = query.Length == 0 ? Array.Empty<UiPartner>() : SearchTradingBuildings(query,
            side == "source" ? IsCopySource : target => CopyTargetHandlesResource(target) && !buildingCopyTargets.Contains(target));
    }

    private bool CopyTargetHandlesResource(Entity target) =>
        target != buildingCopySource && IsCopySource(target) &&
        UiActors.Goods(EntityManager, target, UiActors.Role(EntityManager, target)).Contains(buildingCopyGoods);

    private void QueueCopySelection(string value)
    {
        if (!buildingCopyOpen || string.IsNullOrEmpty(value) || value.Length > 80) return;
        var parts = value.Split('|');
        if (parts.Length != 2 || !IsCopyPhase(parts[0])) return;
        var candidate = parts[1] == "selection" ? SelectedProperty() :
            buildingCopySearchSide == parts[0] && buildingCopyMatches.Any(match => match.Id == parts[1]) &&
                TryEntity(parts[1], out var match) ? match : Entity.Null;
        QueueBuildingCopy(() => ChooseCopyBuilding(parts[0], candidate));
    }

    private void ChooseCopyBuilding(string side, Entity candidate)
    {
        if (side == "source")
        {
            SetCopySource(candidate, "");
            return;
        }
        if (!CopyTargetHandlesResource(candidate))
            throw new InvalidOperationException("Select a different building that trades this resource.");
        if (buildingCopyTargets.Contains(candidate))
            return;
        if (side == "target")
            buildingCopyTargets.Add(candidate);
        else if (IsCopyPhase(side) && TryEntity(side.Substring(8), out var original))
            buildingCopyTargets[buildingCopyTargets.IndexOf(original)] = candidate;
        else
            return;

        // The map stays active when adding multiple buildings. Replacing a single row ends that pick.
        if (buildingCopyPick != "target") FinishCopyPick();
        ClearCopySearch();
        RefreshBuildingCopyReview();
    }

    private void RemoveCopyTarget(string id)
    {
        if (!TryEntity(id, out var target) || !buildingCopyTargets.Remove(target)) return;
        if (buildingCopyPick == "replace:" + id) FinishCopyPick();
        ClearCopySearch();
        RefreshBuildingCopyReview();
    }

    private void RefreshBuildingCopyReview()
    {
        buildingCopyReview = null;
        buildingCopyTargets.RemoveAll(target => !UiActors.Exists(EntityManager, target));
        if (buildingCopyPick.Length > 0 || !HasSelectedSourceRule || buildingCopyTargets.Count == 0) return;
        buildingCopyReview = BriarRuntime.PreviewBuildingTradeBatch(buildingCopySource, buildingCopyTargets,
            buildingCopyGoods, buildingCopyDirection);
        buildingCopyRevision = BriarRuntime.PolicyRevision;
    }

    private void ApplyBuildingCopy(string token)
    {
        if (buildingCopyPick.Length > 0 || buildingCopyReview is not { } review || token != review.Token)
            throw new InvalidOperationException("Review the copy again.");
        buildingCopyReview = null;
        int count = BriarRuntime.ApplyPolicy(review, overwrite: true, transferOptions: false);
        buildingCopyRevision = BriarRuntime.PolicyRevision;
        buildingCopyMessage = count == 0 ? "The selected buildings already use this rule." :
            $"Rule copied to {count} {(count == 1 ? "building" : "buildings")}" +
                (BriarRuntime.IsExportReplay ? " for this test run." : ". Save the game to keep it.");
    }

    private void ClearCopySearch()
    {
        buildingCopySearchSide = "";
        buildingCopyQuery = "";
        buildingCopyMatches = Array.Empty<UiPartner>();
    }

    private void PublishBuildingCopy()
    {
        var review = buildingCopyReview;
        var targets = buildingCopyTargets.Where(target => UiActors.Exists(EntityManager, target)).ToArray();
        var districtOverrides = review != null && BriarRuntime.TryGoods(buildingCopyGoods, out Resource resource)
            ? targets.Where(target =>
                (buildingCopyDirection != "sell" && BriarRuntime.HasDistrictTradePolicy(target, resource, true)) ||
                (buildingCopyDirection != "buy" && BriarRuntime.HasDistrictTradePolicy(target, resource, false))).ToArray()
            : Array.Empty<Entity>();
        buildingCopyPage.Update(JsonConvert.SerializeObject(new
        {
            open = true,
            source = IsCopySource(buildingCopySource) ? ToCopyPartner(buildingCopySource) : null,
            target = targets.Length > 0 ? ToCopyPartner(targets[0]) : null,
            targets = targets.Select(ToCopyPartner).ToArray(),
            goods = buildingCopyGoods,
            resources = buildingCopyResources,
            rule = buildingCopyRule,
            direction = buildingCopyDirection,
            buyAvailable = buildingCopyBuyAvailable,
            sellAvailable = buildingCopySellAvailable,
            pick = buildingCopyPick,
            searchSide = buildingCopySearchSide,
            searchQuery = buildingCopyQuery,
            matches = buildingCopyMatches,
            preview = review == null ? null : new
            {
                token = review.Token,
                replaces = review.Conflicts > 0,
                district = districtOverrides.Length > 0,
                targetCount = review.TargetBuildings,
                conflicts = review.Conflicts,
                conflictTargets = review.Changes.Where(change => change.Conflict).Select(change => ToCopyPartner(change.Owner)).ToArray(),
                districtTargets = districtOverrides.Length,
                districtOverrideTargets = districtOverrides.Select(ToCopyPartner).ToArray(),
                changed = review.Changes.Count,
                same = review.SameRules
            },
            message = buildingCopyMessage.Length > 0 || !IsCopySource(buildingCopySource) || HasSelectedSourceRule
                ? buildingCopyMessage : "No saved trade rule for this resource and side. Choose another rule or source."
        }, JsonSettings));
    }
}
