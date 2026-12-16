#nullable enable
using System;
using System.Linq;
using Colossal.UI.Binding;
using Game.Areas;
using Game.Buildings;
using Newtonsoft.Json;
using Unity.Entities;

namespace Cargo3.Briar;

public sealed partial class UiEditor
{
    private DistrictCopyState? districtCopy;
    private string? pendingDistrictCopySearch;

    private sealed class DistrictCopyState
    {
        public UiPartner? Source { get; set; }
        public string Role { get; set; } = "";
        public string Goods { get; set; } = "";
        public string[] Resources { get; set; } = Array.Empty<string>();
        public string Direction { get; }
        public DistrictTradeSideView? Rule { get; set; }
        public string Error { get; set; } = "";
        public bool Pick { get; set; }
        public UiPartner? Candidate { get; set; }
        public DistrictCopySearchView Search { get; set; } = new();
        public DistrictCopyPreview? Preview { get; set; }

        internal Entity SourceEntity;
        internal Entity LastSelection;
        internal Entity CandidateEntity;
        internal int Revision;
        internal bool Buy => Direction == "buy";

        internal DistrictCopyState(string direction) => Direction = direction;
    }

    private sealed class DistrictCopySearchView
    {
        public string Query { get; set; } = "";
        public UiPartner[] Results { get; set; } = Array.Empty<UiPartner>();
    }

    private sealed class DistrictCopyRequest
    {
        public string[] Districts { get; set; } = Array.Empty<string>();
        public string Role { get; set; } = "";
        public string Goods { get; set; } = "";
    }

    private void RegisterDistrictCopy()
    {
        AddBinding(new TriggerBinding<string>(Group, "districtCopyOpen", direction =>
        {
            if (direction is "buy" or "sell")
                QueueDistrictOpen(building, direction);
        }));
        AddBinding(new TriggerBinding<string>(Group, "districtCopyGoods", resource => QueueDistrictCopy(copy =>
        {
            if (!copy.Resources.Contains(resource))
                throw new InvalidOperationException("Select a resource handled by the source building.");
            copy.Goods = resource;
            RefreshDistrictCopyRule(copy);
        })));
        AddBinding(new TriggerBinding<string>(Group, "districtCopyMap",
            mode => QueueDistrictCopy(copy => StartDistrictCopyPick(copy, mode))));
        AddBinding(new TriggerBinding<string>(Group, "districtCopySearch", query =>
        {
            if (districtCopy != null && query != null && query.Length <= 100)
                pendingDistrictCopySearch = query;
        }));
        AddBinding(new TriggerBinding<string>(Group, "districtCopySource",
            id => QueueDistrictCopy(copy => ChooseDistrictCopySource(copy, id))));
        AddBinding(new TriggerBinding<string>(Group, "districtCopyPreview",
            json => QueueDistrictCopy(copy => PreviewDistrictCopy(copy, json))));
        AddBinding(new TriggerBinding<string>(Group, "districtCopyApply",
            token => QueueDistrictCopy(copy => ApplyDistrictCopy(copy, token))));
    }

    private void QueueDistrictCopy(Action<DistrictCopyState> act)
    {
        if (districtCopy is not { } current) return;
        QueueDistrictCommand(() =>
        {
            if (districtCopy != current) return;
            districtNote = "";
            act(current);
            PublishDistrictPolicy();
        });
    }

    private void OpenDistrictCopy(Entity source, string requestedResource, string direction)
    {
        districtCopy = new DistrictCopyState(direction);
        SetDistrictCopySource(districtCopy, source, requestedResource);
        if (UiActors.Exists(EntityManager, source) &&
            EntityManager.HasComponent<CurrentDistrict>(source))
        {
            var district = EntityManager.GetComponentData<CurrentDistrict>(source).m_District;
            if (districtChoices.Any(item => item.Id == Id(district)))
                districtOwner = district;
        }
        PublishDistrictPolicy();
    }

    private void SetDistrictCopySource(DistrictCopyState copy, Entity source, string requestedResource)
    {
        string role = UiActors.Role(EntityManager, source);
        if (!UiActors.TradingRoles.Contains(role))
            throw new InvalidOperationException("Select a business as the source.");
        var resources = UiActors.Goods(EntityManager, source, role);
        if (resources.Length == 0)
            throw new InvalidOperationException("This building has no trade resources.");
        copy.SourceEntity = source;
        copy.Source = ToCopyPartner(source);
        copy.Role = role;
        copy.Resources = resources;
        copy.Goods = resources.Contains(requestedResource) ? requestedResource :
            resources.FirstOrDefault(resource => BriarRuntime.HasDistrictCopySourceTrade(source, resource, copy.Buy)) ??
            resources[0];
        StartDistrictCopyPick(copy, "cancel");
        RefreshDistrictCopyRule(copy);
    }

    private void RefreshDistrictCopyRule(DistrictCopyState copy)
    {
        copy.Preview = null;
        copy.Rule = null;
        copy.Revision = BriarRuntime.PolicyRevision;
        copy.Error = "";
        try
        {
            var rule = BriarRuntime.ReadDistrictCopyRule(copy.SourceEntity, copy.Goods, copy.Buy);
            rule.Partners = rule.Partners.Select(partner =>
            {
                if (!TryEntity(partner.Id, out var entity) || !UiActors.Exists(EntityManager, entity))
                    return partner;
                var detail = ToCopyPartner(entity);
                detail.Priority = partner.Priority;
                return detail;
            }).ToArray();
            copy.Rule = rule;
        }
        catch (InvalidOperationException error)
        {
            copy.Error = error.Message;
        }
    }

    private void StartDistrictCopyPick(DistrictCopyState copy, string mode)
    {
        if (mode is not ("pick" or "cancel")) return;
        copy.Pick = mode == "pick";
        copy.LastSelection = selected.selectedEntity;
        copy.Candidate = null;
        copy.CandidateEntity = Entity.Null;
        copy.Search = new DistrictCopySearchView();
        copy.Preview = null;
    }

    private void UpdateDistrictCopy(DistrictCopyState copy)
    {
        if (copy.Revision != BriarRuntime.PolicyRevision)
        {
            RefreshDistrictCopyRule(copy);
            PublishDistrictPolicy();
        }
        if (!copy.Pick || copy.LastSelection == selected.selectedEntity) return;
        copy.LastSelection = selected.selectedEntity;
        var property = SelectedProperty();
        copy.CandidateEntity = UiActors.TradingRoles.Contains(UiActors.Role(EntityManager, property))
            ? property : Entity.Null;
        copy.Candidate = copy.CandidateEntity == Entity.Null ? null : ToCopyPartner(copy.CandidateEntity);
        PublishDistrictPolicy();
    }

    private void SearchDistrictCopy(DistrictCopyState copy, string query)
    {
        StartDistrictCopyPick(copy, "cancel");
        copy.Search = new DistrictCopySearchView { Query = query, Results = SearchTradingBuildings(query) };
        PublishDistrictPolicy();
    }

    private void ChooseDistrictCopySource(DistrictCopyState copy, string id)
    {
        if (id == "selection" && copy.Pick && copy.CandidateEntity != Entity.Null)
            SetDistrictCopySource(copy, copy.CandidateEntity, copy.Goods);
        else if (id != null && id.Length <= 40 && copy.Search.Results.Any(item => item.Id == id) &&
            TryEntity(id, out var candidate))
            SetDistrictCopySource(copy, candidate, copy.Goods);
        else
            throw new InvalidOperationException("Select a valid source building.");
    }

    private void PreviewDistrictCopy(DistrictCopyState copy, string json)
    {
        copy.Preview = null;
        if (copy.Pick || json == null || json.Length > 100_000)
            throw new InvalidOperationException("Finish choosing the source before reviewing the copy.");
        var request = JsonConvert.DeserializeObject<DistrictCopyRequest>(json, JsonSettings);
        if (request?.Districts == null || request.Districts.Length > districtChoices.Length)
            throw new InvalidOperationException("Select valid target districts.");
        var targets = new Entity[request.Districts.Length];
        for (int i = 0; i < targets.Length; ++i)
        {
            string id = request.Districts[i];
            if (id == null || id.Length > 40 || !districtChoices.Any(item => item.Id == id) ||
                !TryEntity(id, out targets[i]))
                throw new InvalidOperationException("Select valid target districts.");
        }
        copy.Preview = BriarRuntime.PreviewDistrictRuleCopy(copy.SourceEntity, copy.Goods, copy.Buy, targets,
            request.Role, request.Goods);
    }

    private void ApplyDistrictCopy(DistrictCopyState copy, string token)
    {
        if (copy.Pick || copy.Preview is not { } review || review.Token != token)
            throw new InvalidOperationException("Review the copy again before applying it.");
        copy.Preview = null;
        int changed = BriarRuntime.ApplyDistrictRuleCopy(review);
        RefreshDistrictCopyRule(copy);
        districtNote = changed == 0 ? "The selected districts already have this rule." :
            $"Rules copied to {changed} {(changed == 1 ? "district" : "districts")}" +
            (BriarRuntime.IsExportReplay ? " for this test run." : ". Save the game to keep the changes.");
    }
}
