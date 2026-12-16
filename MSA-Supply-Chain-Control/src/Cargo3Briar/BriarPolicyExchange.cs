using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Game.Buildings;
using Game.Economy;
using Game.Objects;
using Game.Prefabs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Unity.Collections;
using Unity.Entities;

namespace Cargo3.Briar;

internal sealed class PolicyOptionValues
{
    public bool Enabled { get; set; }
    public bool TestTradeGate { get; set; }
    public bool TestStockRefill { get; set; }
    public bool Commercial { get; set; }
    public bool Office { get; set; }
    public bool Industry { get; set; }
    public bool Signature { get; set; }
    public bool Extractor { get; set; }
    public bool Cargo { get; set; }
    public bool Warehouse { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? MaximumOrderTonnes { get; set; }

    internal static PolicyOptionValues From(UiOptions options) => options == null ? null : new()
    {
        Enabled = options.Enabled, TestTradeGate = options.TestTradeGate, TestStockRefill = options.TestStockRefill,
        Commercial = options.Commercial, Office = options.Office, Industry = options.Industry,
        Signature = options.Signature, Extractor = options.Extractor, Cargo = options.Cargo, Warehouse = options.Warehouse,
        MaximumOrderTonnes = options.MaximumOrderTonnes
    };

    internal void Apply(UiOptions options)
    {
        options.Enabled = Enabled;
        options.TestTradeGate = TestTradeGate;
        options.TestStockRefill = TestStockRefill;
        options.Commercial = Commercial;
        options.Office = Office;
        options.Industry = Industry;
        options.Signature = Signature;
        options.Extractor = Extractor;
        options.Cargo = Cargo;
        options.Warehouse = Warehouse;
        if (MaximumOrderTonnes.HasValue)
            options.MaximumOrderTonnes = MaximumOrderTonnes.Value;
        options.ApplyAndSave();
    }
}

internal sealed class PolicyPreview
{
    public string Name { get; set; }
    public string Kind { get; set; }
    public string Token { get; set; } = Guid.NewGuid().ToString("N");
    public int TargetBuildings { get; set; }
    public int TargetRules { get; set; }
    public int NewRules { get; set; }
    public int SameRules { get; set; }
    public int Conflicts { get; set; }
    public int UnmatchedRules { get; set; }
    public string[] MissingBuildings { get; set; } = Array.Empty<string>();
    public string[] MissingDistricts { get; set; } = Array.Empty<string>();
    public string[] ConflictExamples { get; set; } = Array.Empty<string>();
    public string[] FileIssues { get; set; } = Array.Empty<string>();
    public PolicyOptionValues Options { get; set; }
    public ProducerOrderSettings ProducerOrders { get; set; }
    public bool HasBaseStock { get; set; }

    internal int Revision;
    internal StockOrderRule BaseStock;
    internal Dictionary<string, Entity> Actors;
    internal List<PolicyChange> Changes;
    internal List<DistrictPolicyChange> DistrictChanges = new();
    internal Action ValidateTargets;
}

internal sealed class DistrictPolicyChange
{
    internal DistrictPolicyRule Rule;
    internal bool Conflict;
}

internal sealed class PolicyChange
{
    internal PolicyRule Rule;
    internal string RemovedGoods;
    internal Entity Owner;
    internal bool Conflict;
    internal bool UsesCurrentActorKeys;
}

internal sealed class CityPolicyReset
{
    public string City { get; set; }
    public string Token { get; } = Guid.NewGuid().ToString("N");
    public int Rules { get; set; }
    internal int Revision;
}

internal static partial class BriarRuntime
{
    private static readonly JsonSerializerSettings PolicyJson = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        DateParseHandling = DateParseHandling.None,
        MaxDepth = 24
    };

    internal static string ExchangeFolder => Path.Combine(Folder, "Policies");

    internal static string WriteSaveState(StorageRefillingEntry[] storageRefilling = null) => JsonConvert.SerializeObject(new PolicySaveState
    {
        Profile = profile,
        Overrides = local,
        SteeringPaused = SteeringPaused,
        StorageRefilling = storageRefilling
    }, PolicyJson);

    internal static string[] PolicyFiles()
    {
        var names = Directory.Exists(ExchangeFolder)
            ? Directory.EnumerateFiles(ExchangeFolder, "*.json").Select(Path.GetFileName)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();
        return names.ToArray();
    }

    internal static string ExportPolicy(Entity selection, string scope)
    {
        if (!HasLoadedProfile)
            throw new InvalidOperationException("Load a city first.");
        if (scope is not ("city" or "district" or "building"))
            throw new InvalidOperationException("Select a policy scope.");
        var property = Property(selection);
        var district = PolicyDistrict(property);
        if (scope == "building" && !UiActors.Exists(em, property) || scope == "district" && district == Entity.Null)
            throw new InvalidOperationException("Select a building in the area you want to export.");

        var document = BuildPolicyExportDocument(property, district, scope);
        return WritePolicyExport(document);
    }

    private static string WritePolicyExport(PolicyDocument document) => WritePolicyFile(document, ExchangeFolder);

    private static string WritePolicyFile(PolicyDocument document, string folder)
    {
        ValidateDocument(document);
        Directory.CreateDirectory(folder);
        string file = string.Concat(document.PolicySource.Select(character => char.IsLetterOrDigit(character) ? character : '-')) +
            "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + ".json";
        string output = Path.Combine(folder, file);
        string temporary = output + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
                JsonSerializer.Create(PolicyJson).Serialize(writer, document);
            File.Move(temporary, output);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return file;
    }

    internal static CityPolicyReset PreviewCityReset(string city)
    {
        if (!HasLoadedProfile)
            throw new InvalidOperationException("Load a city first.");
        var export = BuildPolicyExportDocument(Entity.Null, Entity.Null, "city");
        return new CityPolicyReset
        {
            City = string.IsNullOrWhiteSpace(city) ? "Current city" : city,
            Rules = export.Rules.Length + export.DistrictRules.Length,
            Revision = PolicyRevision
        };
    }

    internal static string ResetCityPolicies(CityPolicyReset preview, string token) =>
        CommitCityPolicyReset(preview, token, WritePolicyExport);

    private static string CommitCityPolicyReset(CityPolicyReset preview, string token, Func<PolicyDocument, string> saveBackup)
    {
        if (!HasLoadedProfile || preview == null || preview.Revision != PolicyRevision || preview.Token != token)
            throw new InvalidOperationException("Review the city reset again.");
        var backup = BuildPolicyExportDocument(Entity.Null, Entity.Null, "city");
        backup.PolicySource = "Before reset - " + preview.City;
        var file = saveBackup(backup);
        profile = new PolicyDocument { Format = 1, Scope = "WholeMap", PolicySource = preview.City };
        local = new PolicyOverrides();
        Terminal = Entity.Null;
        Actors.Clear();
        ActorKeys.Clear();
        Rebuild();
        Status = $"{preview.City} · Rules: 0";
        return file;
    }

    private static PolicyDocument BuildPolicyExportDocument(Entity property, Entity district, string scope)
    {
        // Keep rules for missing buildings in a full-city export so they survive save migration.
        var rules = new Dictionary<(string, string), PolicyRule>();
        foreach (var row in profile.Rules)
            rules[(ExportKey(row.Owner), row.Goods)] = row;
        foreach (var row in profile.Removed.Concat(local.Removed))
            rules.Remove((ExportKey(row.Owner), row.Goods));
        foreach (var row in local.Rules)
            rules[(ExportKey(row.Owner), row.Goods)] = row;
        var rows = rules.Values
            .Where(row => scope == "city" ||
                Actors.TryGetValue(row.Owner, out var owner) &&
                (scope == "building" ? owner == property : District(owner) == district))
            .Select(row => Rekey(row, ExportKey))
            .OrderBy(row => row.Owner, StringComparer.Ordinal).ThenBy(row => row.Goods, StringComparer.Ordinal)
            .ToArray();
        var removed = local.Removed.Concat(profile.Removed)
            .Where(row => !rules.ContainsKey((ExportKey(row.Owner), row.Goods)) && (scope == "city" ||
                Actors.TryGetValue(row.Owner, out var owner) &&
                (scope == "building" ? owner == property : District(owner) == district)))
            .GroupBy(row => (ExportKey(row.Owner), row.Goods))
            .Select(group => new RemovedRule { Owner = group.Key.Item1, Goods = group.Key.Goods }).ToArray();
        var districtRows = SavedDistrictRules.Where(row => scope == "city" ||
            scope == "district" && Districts.TryGetValue(row.District, out var ownerDistrict) && ownerDistrict == district)
            .OrderBy(row => UsesDistrictIndex(row.District))
            .Select(row => CanonicalDistrictRule(row, Districts))
            .GroupBy(DistrictRuleKey).Select(group => group.First())
            .Select(row => RekeyDistrictRule(row, ExportKey)).ToArray();
        if (scope != "city" && rows.Length == 0 && removed.Length == 0 && districtRows.Length == 0)
            throw new InvalidOperationException("There are no rules in the selected area.");

        var keys = new HashSet<string>(rows.SelectMany(row => RulePartners(row).Append(row.Owner)).Concat(
            removed.Select(row => row.Owner)).Concat(districtRows.SelectMany(DistrictRulePartners)), StringComparer.Ordinal);
        string label = scope == "city" ? "City" : scope == "district" ? Name(district) : Name(property);
        return new PolicyDocument
        {
            Format = 1,
            Scope = scope == "city" ? "WholeMap" : scope == "district" ? "District" : "Building",
            PolicySource = label,
            Actors = profile.Actors.Concat(local.Actors).Where(actor => keys.Contains(actor.Key))
                .GroupBy(actor => actor.Key, StringComparer.Ordinal).Select(group => group.First()).ToArray(),
            Rules = rows,
            DistrictRules = districtRows,
            Removed = removed,
            Options = scope == "city" ? PolicyOptionValues.From(UiRegistration.Options) : null,
            ProducerOrders = scope == "city" ? profile.ProducerOrders : null,
            BaseStock = scope == "city" ? profile.BaseStock : null,
            ExportsBaseStock = scope == "city"
        };
    }

    internal static PolicyPreview PreviewPolicy(string name)
    {
        if (!HasLoadedProfile)
            throw new InvalidOperationException("Load a city first.");
        if (string.IsNullOrEmpty(name) || !PolicyFiles().Contains(name, StringComparer.Ordinal))
            throw new InvalidOperationException("Choose a Cargo 3 policy file.");

        string file = Path.Combine(ExchangeFolder, name);
        var source = File.ReadAllText(file);
        var imported = ReadPolicyDocument(source);
        using var buildings = FindBuildings();
        using var all = buildings.ToEntityArray(Allocator.Temp);
        var liveDistricts = FindDistricts();
        var matches = MatchBuildings(imported.Actors, all);
        var view = new PolicyPreview
        {
            Name = name,
            Kind = "file",
            Options = imported.Options,
            ProducerOrders = imported.ProducerOrders,
            BaseStock = imported.BaseStock,
            HasBaseStock = imported.BaseStockIncluded,
            FileIssues = imported.Conflicts.Select(ConflictMessage).ToArray(),
            Revision = PolicyRevision,
            Actors = matches,
            Changes = new List<PolicyChange>(),
            MissingBuildings = imported.Actors.Where(actor => !matches.ContainsKey(actor.Key))
                .Select(actor => actor.Name ?? actor.Key).ToArray()
        };
        var missingDistricts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var conflictNames = new List<string>();
        // Two imported keys must never assign competing rules to the same resolved building.
        var duplicateOwners = imported.Rules.Select(row => (row.Owner, row.Goods))
            .Concat(imported.Removed.Select(row => (row.Owner, row.Goods)))
            .Where(row => matches.ContainsKey(row.Owner)).GroupBy(row => (matches[row.Owner], row.Goods))
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        foreach (var row in imported.Rules)
        {
            var districtsMissing = RuleDistricts(row)
                .Where(label => !liveDistricts.TryGetValue(label, out var district) || district == Entity.Null).ToArray();
            foreach (var label in districtsMissing)
                missingDistricts.Add(label);
            if (districtsMissing.Length > 0 || !matches.TryGetValue(row.Owner, out var owner) ||
                duplicateOwners.Contains((owner, row.Goods)) || RulePartners(row).Any(key => !matches.ContainsKey(key)))
            {
                view.UnmatchedRules++;
                continue;
            }
            TryGoods(row.Goods, out var goods);
            bool conflict = EvaluatedRules.TryGetValue((owner, goods), out var current);
            if (conflict && PolicyEquals(current, row, matches))
            {
                view.SameRules++;
                continue;
            }
            view.Changes.Add(new PolicyChange { Owner = owner, Rule = row, Conflict = conflict });
            if (conflict)
            {
                view.Conflicts++;
                if (conflictNames.Count < 12)
                    conflictNames.Add($"{Name(owner)} · {row.Goods}");
            }
            else
                view.NewRules++;
        }
        foreach (var row in imported.Removed)
        {
            if (!matches.TryGetValue(row.Owner, out var owner) || !TryGoods(row.Goods, out var goods) ||
                duplicateOwners.Contains((owner, row.Goods)))
            {
                view.UnmatchedRules++;
                continue;
            }
            if (EvaluatedRules.ContainsKey((owner, goods)))
                AddCopyRemoval(view, conflictNames, owner, row.Goods);
            else
                view.SameRules++;
        }
        var currentDistrictRules = CurrentDistrictRulesByName(liveDistricts);
        var duplicateDistrictRules = DuplicateDistrictTargets(imported.DistrictRules, liveDistricts);
        foreach (var input in imported.DistrictRules)
        {
            if (!liveDistricts.TryGetValue(input.District, out var district) || district == Entity.Null)
            {
                missingDistricts.Add(input.District);
                view.UnmatchedRules++;
                continue;
            }
            if (duplicateDistrictRules.Contains((district, input.Role, input.Goods)) ||
                DistrictRulePartners(input).Any(key => !matches.ContainsKey(key)))
            {
                view.UnmatchedRules++;
                continue;
            }
            var row = CanonicalDistrictRule(input, liveDistricts);
            bool conflict = currentDistrictRules.TryGetValue(DistrictRuleKey(row), out var current);
            if (conflict && SameDistrictRule(current, row, matches))
            {
                view.SameRules++;
                continue;
            }
            view.DistrictChanges.Add(new DistrictPolicyChange { Rule = row, Conflict = conflict });
            if (conflict)
            {
                view.Conflicts++;
                if (conflictNames.Count < 12)
                    conflictNames.Add($"{row.District} · {row.Role} · {row.Goods}");
            }
            else
                view.NewRules++;
        }
        var districtIdentities = view.Changes.Where(change => change.Rule != null)
            .SelectMany(change => RuleDistricts(change.Rule))
            .Concat(view.DistrictChanges.Select(change => change.Rule.District)).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(label => label, label => liveDistricts[label], StringComparer.OrdinalIgnoreCase);
        if (districtIdentities.Count > 0)
            view.ValidateTargets = () => ValidateDistrictIdentities(districtIdentities);
        view.MissingDistricts = missingDistricts.ToArray();
        view.ConflictExamples = conflictNames.ToArray();
        return view;
    }

    internal static int ApplyPolicy(PolicyPreview preview, bool overwrite, bool transferOptions)
    {
        if (preview == null || preview.Revision != PolicyRevision || !HasLoadedProfile)
            throw new InvalidOperationException("Preview the file again after changing policies.");
        if (transferOptions && IsExportReplay)
            throw new InvalidOperationException("Apply game options outside export replay.");
        preview.ValidateTargets?.Invoke();
        var changes = preview.Changes.Where(change => overwrite || !change.Conflict).ToArray();
        var districtChanges = preview.DistrictChanges.Where(change => overwrite || !change.Conflict).ToArray();
        if (changes.Length != 0 || districtChanges.Length != 0)
        {
            var next = CopyOverrides(local);
            var pending = new Dictionary<string, Entity>();
            var byBuilding = new Dictionary<(Entity, string), (string Owner, PolicyRule Rule)>();
            string key(string original)
            {
                var actor = preview.Actors[original];
                if (!UiActors.Exists(em, actor))
                    throw new InvalidOperationException("A building changed. Preview the file again.");
                return KeyFor(actor, next, pending);
            }
            foreach (var change in changes)
            {
                string owner = KeyFor(change.Owner, next, pending);
                var rule = change.Rule == null ? null :
                    change.UsesCurrentActorKeys ? change.Rule.Copy() : Rekey(change.Rule, key);
                if (rule != null)
                    rule.Owner = owner;
                byBuilding.Add((change.Owner, rule?.Goods ?? change.RemovedGoods), (owner, rule));
            }
            if (districtChanges.Length != 0)
            {
                var replacement = CurrentDistrictRulesByName(FindDistricts());
                foreach (var change in districtChanges)
                    replacement[DistrictRuleKey(change.Rule)] = RekeyDistrictRule(change.Rule, key);
                next.DistrictRules = replacement.Values.ToList();
            }
            CommitImported(next, pending, byBuilding);
        }
        if (transferOptions)
        {
            if (preview.ProducerOrders != null)
                profile.ProducerOrders = preview.ProducerOrders;
            if (preview.HasBaseStock)
                profile.BaseStock = preview.BaseStock;
            if (preview.ProducerOrders != null || preview.HasBaseStock)
                PolicyRevision++;
            if (preview.Options != null && UiRegistration.Options is { } options)
                preview.Options.Apply(options);
        }
        return changes.Length + districtChanges.Length;
    }

    internal static PolicyPreview PreviewCopy(Entity template, Entity selection, string scope, string resource,
        string[] targetRoles, string direction, string recipeFilter)
    {
        if (!HasLoadedProfile || !UiActors.Exists(em, template) || !UiActors.Exists(em, selection))
            throw new InvalidOperationException("Select a source and a destination building.");
        if (scope is not ("building" or "district"))
            throw new InvalidOperationException("Select a copy scope.");
        var role = UiActors.Role(em, template);
        if (!UiActors.TradingRoles.Contains(role))
            throw new InvalidOperationException("Select a business with a Cargo 3 policy.");
        if (targetRoles.Length == 0) targetRoles = new[] { role };
        if (targetRoles.Any(type => !UiActors.TradingRoles.Contains(type)) ||
            direction is not ("both" or "buy" or "sell") ||
            recipeFilter is not ("any" or "produces" or "uses" or "own" or "same") ||
            (resource == "*" && (direction != "both" || recipeFilter != "any")))
            throw new InvalidOperationException("Select a valid building type, resource and trade direction.");
        if (recipeFilter is "own" or "same")
        {
            if (scope != "district" || direction != "buy" || targetRoles.Length != 1)
                throw new InvalidOperationException("Choose one business type and a source purchase rule.");
            return PreviewDistrictBuyCopy(template, role, selection, resource, targetRoles[0], recipeFilter == "same");
        }
        if (scope == "building" && !targetRoles.Contains(UiActors.Role(em, selection)))
            throw new InvalidOperationException("Select a destination with one of the chosen building types.");

        var rows = EvaluatedRules.Where(entry => entry.Key.Owner == template &&
                (resource == "*" || resource == entry.Value.Goods))
            .Select(entry => entry.Value).ToList();
        if (rows.Count == 0 && resource != "*" && TryGoods(resource, out var selected))
        {
            if ((Effective(template, selected, true) ?? Effective(template, selected, false)) is { } fallback)
            {
                var copied = fallback.Copy();
                copied.Goods = resource;
                rows.Add(copied);
            }
        }
        if (rows.Count == 0)
            throw new InvalidOperationException("The source has no configured rules for the selected resources.");

        var view = new PolicyPreview
        {
            Name = scope == "building" ? Name(selection) : Name(PolicyDistrict(selection)),
            Kind = scope,
            Revision = PolicyRevision,
            Actors = Actors,
            Changes = new List<PolicyChange>()
        };
        var conflicts = new List<string>();
        var targetRules = resource == "*" ? EvaluatedRules.ToLookup(entry => entry.Key.Owner, entry => entry.Value) : null;
        var sourceGoods = resource == "*" ? rows.Select(row => row.Goods).ToHashSet(StringComparer.Ordinal) : null;
        void addFor(Entity target)
        {
            string targetRole = UiActors.Role(em, target);
            if (target == template || !targetRoles.Contains(targetRole)) return;
            var goods = new HashSet<string>(UiActors.Goods(em, target, targetRole), StringComparer.Ordinal);
            foreach (var source in rows)
            {
                TryGoods(source.Goods, out var commodity);
                if (source.Goods != "*" && (!goods.Contains(source.Goods) ||
                    recipeFilter != "any" && !UiActors.MatchesRecipe(em, target, commodity, recipeFilter == "produces")))
                    continue;
                bool conflict = EvaluatedRules.TryGetValue((target, commodity), out var current);
                var row = direction == "both" ? source : CopyTradeSide(source, current, template, commodity, direction == "buy");
                if (RulePartners(row).Any(key => !Actors.TryGetValue(key, out var actor) || actor == target ||
                    !UiActors.Exists(em, actor)))
                {
                    view.UnmatchedRules++;
                    continue;
                }
                if (conflict && PolicyEquals(current, row, Actors, target))
                {
                    view.SameRules++;
                    continue;
                }
                view.Changes.Add(new PolicyChange { Owner = target, Rule = row, Conflict = conflict });
                if (conflict)
                {
                    view.Conflicts++;
                    if (conflicts.Count < 12)
                        conflicts.Add($"{Name(target)} · {row.Goods}");
                }
                else
                    view.NewRules++;
            }
            if (targetRules != null)
                foreach (var current in targetRules[target])
                    if (!sourceGoods.Contains(current.Goods))
                        AddCopyRemoval(view, conflicts, target, current.Goods);
        }
        if (scope == "district")
        {
            var district = PolicyDistrict(selection);
            if (district == Entity.Null)
                throw new InvalidOperationException("Select a building inside a district.");
            using var query = FindBuildings();
            using var all = query.ToEntityArray(Allocator.Temp);
            foreach (var target in all)
                if (District(target) == district)
                    addFor(target);
        }
        else
            addFor(selection);

        view.ConflictExamples = conflicts.ToArray();
        return view;
    }

    private static PolicyPreview PreviewDistrictBuyCopy(Entity template, string templateRole, Entity selection,
        string sourceGoods, string targetRole, bool sameGood)
    {
        var district = PolicyDistrict(selection);
        if (district == Entity.Null)
            throw new InvalidOperationException("Select a district or a building inside one.");
        if (!TryGoods(sourceGoods, out var commodity) ||
            !UiActors.Goods(em, template, templateRole).Contains(sourceGoods, StringComparer.Ordinal) ||
            Effective(template, commodity, true) is not { } source)
            throw new InvalidOperationException("The source has no configured purchase rule for this resource.");
        if (source.BuyMode == 4 && targetRole != "Cargo")
            throw new InvalidOperationException("No buying can only be copied to cargo terminals.");
        var liveDistricts = FindDistricts();
        var partners = BuyPartners(source).Distinct(StringComparer.Ordinal).ToArray();
        var districtLabels = source.BuyDistrictTiers.SelectMany(tier => tier).Concat(source.BuyDeniedDistricts)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        ValidateTemplatePartners();
        if (districtLabels.Any(label => !liveDistricts.TryGetValue(label, out var entity) || entity == Entity.Null))
            throw new InvalidOperationException("The source rule has a missing district.");
        var districtIdentities = districtLabels.ToDictionary(label => label, label => liveDistricts[label],
            StringComparer.OrdinalIgnoreCase);
        Resource? only = sameGood ? commodity : null;
        var targets = DistrictBuyTargets(district, template, targetRole, only);
        var view = new PolicyPreview
        {
            Name = Name(district),
            Kind = "district",
            Revision = PolicyRevision,
            TargetBuildings = targets.Select(pair => pair.Owner).Distinct().Count(),
            TargetRules = targets.Count,
            Actors = Actors,
            Changes = new List<PolicyChange>()
        };
        var conflicts = new List<string>();
        foreach (var (target, resource) in targets.OrderBy(pair => pair.Owner.Index).ThenBy(pair => pair.Resource))
        {
            if (partners.Any(key => Actors[key] == target))
            {
                view.UnmatchedRules++;
                continue;
            }
            EvaluatedRules.TryGetValue((target, resource), out var exact);
            var currentBuy = Effective(target, resource, true);
            bool conflict = currentBuy != null;
            if (SameBuyPolicy(currentBuy, source))
            {
                view.SameRules++;
                continue;
            }
            var result = exact?.Copy() ?? new PolicyRule { Goods = resource.ToString() };
            CopyBuySide(source, result);
            view.Changes.Add(new PolicyChange { Owner = target, Rule = result, Conflict = conflict, UsesCurrentActorKeys = true });
            if (conflict)
            {
                view.Conflicts++;
                conflicts.Add($"{Name(target)} · {result.Goods}");
            }
            else
                view.NewRules++;
        }
        view.ConflictExamples = conflicts.ToArray();
        view.ValidateTargets = () =>
        {
            if (!UiActors.Exists(em, template) || !UiActors.Exists(em, district) ||
                UiActors.Role(em, template) != templateRole ||
                !UiActors.Goods(em, template, templateRole).Contains(sourceGoods, StringComparer.Ordinal) ||
                !targets.SetEquals(DistrictBuyTargets(district, template, targetRole, only)))
                throw new InvalidOperationException("The district or businesses changed. Preview the copy again.");
            ValidateTemplatePartners();
            if (districtIdentities.Count > 0)
                ValidateDistrictIdentities(districtIdentities);
        };
        return view;

        void ValidateTemplatePartners()
        {
            if (partners.Any(key => !Actors.TryGetValue(key, out var actor) || !UiActors.Exists(em, actor)))
                throw new InvalidOperationException("The source rule has a missing partner.");
        }
    }

    private static HashSet<(Entity Owner, Resource Resource)> DistrictBuyTargets(Entity district, Entity template,
        string role, Resource? only)
    {
        var result = new HashSet<(Entity, Resource)>();
        using var query = FindBuildings();
        using var all = query.ToEntityArray(Allocator.Temp);
        foreach (var target in all)
            if (target != template && District(target) == district && UiActors.Role(em, target) == role)
            {
                var goodsList = UiActors.Goods(em, target, role);
                foreach (var goods in goodsList)
                    if (TryGoods(goods, out var resource) && (!only.HasValue || only.Value == resource) &&
                        (role is "Cargo" or "Warehouse" or "Commercial" ||
                        UiActors.MatchesRecipe(em, target, resource, produces: false)))
                        result.Add((target, resource));
            }
        return result;
    }

    internal static Entity PolicyDistrict(Entity property) =>
        property != Entity.Null && em.Exists(property) && em.HasComponent<Game.Areas.District>(property)
            ? property : District(property);

    private static void ValidateDistrictIdentities(Dictionary<string, Entity> expected)
    {
        var current = FindDistricts();
        if (expected.Any(previous => !current.TryGetValue(previous.Key, out var now) || now != previous.Value))
            throw new InvalidOperationException("A district changed. Preview the policies again.");
    }

    private static IEnumerable<string> BuyPartners(PolicyRule rule) =>
        rule.BuyPartnerTiers.SelectMany(tier => tier).Concat(rule.BuyDeniedPartners);

    private static bool SameBuyPolicy(PolicyRule current, PolicyRule source)
    {
        if (current?.HasBuyFilter != true && !source.HasBuyFilter)
            return true;
        var existing = new PolicyRule { Owner = "" };
        var proposed = new PolicyRule { Owner = "" };
        CopyBuySide(current ?? new PolicyRule(), existing);
        CopyBuySide(source, proposed);
        // A city may use several historical actor keys for the same building.
        var serializer = JsonSerializer.Create(PolicyJson);
        return JToken.DeepEquals(JObject.FromObject(Rekey(existing, ExportKey), serializer),
            JObject.FromObject(Rekey(proposed, ExportKey), serializer));
    }

    private static void CopyBuySide(PolicyRule source, PolicyRule target)
    {
        target.BuyConfigured = true;
        target.BuyMode = source.BuyMode;
        target.BuySource = source.BuySource;
        target.BuyPartnerTiers = source.BuyPartnerTiers;
        target.BuyDistrictTiers = source.BuyDistrictTiers;
        target.BuyDeniedPartners = source.BuyDeniedPartners;
        target.BuyDeniedDistricts = source.BuyDeniedDistricts;
    }

    private static void AddCopyRemoval(PolicyPreview view, List<string> conflicts, Entity owner, string resource)
    {
        view.Changes.Add(new PolicyChange { Owner = owner, RemovedGoods = resource, Conflict = true });
        view.Conflicts++;
        if (conflicts.Count < 12)
            conflicts.Add($"Remove {Name(owner)} · {resource}");
    }

    private static PolicyRule CopyTradeSide(PolicyRule source, PolicyRule existing, Entity template,
        Resource commodity, bool buy)
    {
        var rule = existing?.Copy() ?? new PolicyRule
        {
            Owner = source.Owner, Goods = source.Goods, PreferredWaitMinutes = source.PreferredWaitMinutes
        };
        var side = Effective(template, commodity, buy) ?? new PolicyRule();
        if (buy)
        {
            CopyBuySide(side, rule);
        }
        else
        {
            rule.SellConfigured = true;
            rule.SellMode = side.SellMode;
            rule.SellConsumerMode = side.SellConsumerMode;
            rule.SellPartnerTiers = side.SellPartnerTiers;
            rule.SellDistrictTiers = side.SellDistrictTiers;
            rule.SellDeniedPartners = side.SellDeniedPartners;
            rule.SellDeniedDistricts = side.SellDeniedDistricts;
        }
        return rule;
    }

    private static EntityQuery FindBuildings() => em.CreateEntityQuery(new EntityQueryDesc
    {
        All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<PrefabRef>() },
        None = new[] { ComponentType.ReadOnly<Game.Common.Deleted>(), ComponentType.ReadOnly<Game.Common.Destroyed>(),
            ComponentType.ReadOnly<Game.Tools.Temp>() }
    });

    private static void CommitImported(PolicyOverrides next, Dictionary<string, Entity> pending,
        Dictionary<(Entity, string Goods), (string Owner, PolicyRule Rule)> byBuilding)
    {
        StagePolicyChanges(next, byBuilding);
        ApplyOverrides(next, pending);
    }

    private static void StagePolicyChanges(PolicyOverrides next,
        Dictionary<(Entity, string Goods), (string Owner, PolicyRule Rule)> byBuilding)
    {
        next.Rules.RemoveAll(row => Actors.TryGetValue(row.Owner, out var owner) && byBuilding.ContainsKey((owner, row.Goods)));
        next.Removed.RemoveAll(row => Actors.TryGetValue(row.Owner, out var owner) && byBuilding.ContainsKey((owner, row.Goods)));
        foreach (var pair in byBuilding)
            if (pair.Value.Rule == null)
                next.Removed.Add(new RemovedRule { Owner = pair.Value.Owner, Goods = pair.Key.Goods });
            else
                next.Rules.Add(pair.Value.Rule);
    }

    private static bool PolicyEquals(PolicyRule current, PolicyRule imported, Dictionary<string, Entity> matches,
        Entity destination = default)
    {
        var serializer = JsonSerializer.Create(PolicyJson);
        // Asset identity is independent of the arbitrary actor key written into an export.
        string comparable(Entity entity) => ActorKeys.TryGetValue(entity, out var key) ? key : "#" + Id(entity);
        var before = Rekey(current, key => Actors.TryGetValue(key, out var entity) ? comparable(entity) : key);
        var after = Rekey(imported, key => comparable(matches[key]));
        if (destination != Entity.Null)
            after.Owner = comparable(destination);
        return JToken.DeepEquals(JObject.FromObject(before, serializer), JObject.FromObject(after, serializer));
    }

    private static string ExportKey(string key) =>
        Actors.TryGetValue(key, out var entity) && ActorKeys.TryGetValue(entity, out var canonical) ? canonical : key;

    private static (string District, string Role, string Goods) DistrictRuleKey(DistrictPolicyRule row) =>
        (row.District.ToUpperInvariant(), row.Role, row.Goods);

    private static Dictionary<(string District, string Role, string Goods), DistrictPolicyRule> CurrentDistrictRulesByName(
        Dictionary<string, Entity> liveDistricts) =>
        SavedDistrictRules.OrderBy(row => UsesDistrictIndex(row.District))
            .Select(row => CanonicalDistrictRule(row, liveDistricts)).GroupBy(DistrictRuleKey)
            .ToDictionary(group => group.Key, group => group.First());

    private static HashSet<(Entity District, string Role, string Goods)> DuplicateDistrictTargets(
        DistrictPolicyRule[] rows, Dictionary<string, Entity> liveDistricts) =>
        rows.Where(row => liveDistricts.TryGetValue(row.District, out var district) && district != Entity.Null)
            .GroupBy(row => (liveDistricts[row.District], row.Role, row.Goods))
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();

    private static DistrictPolicyRule CanonicalDistrictRule(DistrictPolicyRule row, Dictionary<string, Entity> liveDistricts)
    {
        if (!UsesDistrictIndex(row.District) || !liveDistricts.TryGetValue(row.District, out var district) ||
            district == Entity.Null)
            return row;
        var name = Name(district);
        if (name.Length == 0 || !liveDistricts.TryGetValue(name, out var named) || named != district)
            return row;
        return new DistrictPolicyRule { District = name, Role = row.Role, Goods = row.Goods, Buy = row.Buy, Sell = row.Sell };
    }

    private static DistrictPolicyRule RekeyDistrictRule(DistrictPolicyRule row, Func<string, string> key) => new()
    {
        District = row.District,
        Role = row.Role,
        Goods = row.Goods,
        Buy = RekeySide(row.Buy, key),
        Sell = RekeySide(row.Sell, key)
    };

    private static DistrictTradeSide RekeySide(DistrictTradeSide side, Func<string, string> key) =>
        side == null ? null : new() { Mode = side.Mode, Partners = side.Partners.Select(tier => tier.Select(key).ToArray()).ToArray() };

    private static bool SameDistrictRule(DistrictPolicyRule current, DistrictPolicyRule imported,
        Dictionary<string, Entity> matches)
    {
        var before = RekeyDistrictRule(current, ExportKey);
        var after = RekeyDistrictRule(imported, key => ActorKeys.TryGetValue(matches[key], out var canonical)
            ? canonical : "#" + Id(matches[key]));
        after.District = before.District;
        var serializer = JsonSerializer.Create(PolicyJson);
        return JToken.DeepEquals(JObject.FromObject(before, serializer), JObject.FromObject(after, serializer));
    }

    private static PolicyRule Rekey(PolicyRule row, Func<string, string> key)
    {
        var revised = row.Copy();
        revised.Owner = key(row.Owner);
        revised.BuyPartnerTiers = row.BuyPartnerTiers.Select(tier => tier.Select(key).ToArray()).ToArray();
        revised.SellPartnerTiers = row.SellPartnerTiers.Select(tier => tier.Select(key).ToArray()).ToArray();
        revised.BuyDeniedPartners = row.BuyDeniedPartners.Select(key).ToArray();
        revised.SellDeniedPartners = row.SellDeniedPartners.Select(key).ToArray();
        return revised;
    }

    private static IEnumerable<string> RulePartners(PolicyRule rule) =>
        rule.BuyPartnerTiers.SelectMany(tier => tier).Concat(rule.SellPartnerTiers.SelectMany(tier => tier))
            .Concat(rule.BuyDeniedPartners).Concat(rule.SellDeniedPartners);

    private static IEnumerable<string> RuleDistricts(PolicyRule rule) =>
        rule.BuyDistrictTiers.SelectMany(tier => tier).Concat(rule.SellDistrictTiers.SelectMany(tier => tier))
            .Concat(rule.BuyDeniedDistricts).Concat(rule.SellDeniedDistricts);

    private static PolicyDocument ReadPolicyDocument(string text)
    {
        var document = JsonConvert.DeserializeObject<PolicyDocument>(text, PolicyJson);
        ValidateDocument(document);
        return document;
    }

    private static void ValidateDocument(PolicyDocument document)
    {
        if (document?.Format != 1 || document.Actors == null || document.Rules == null || document.Removed == null ||
            document.DistrictRules == null ||
            document.Conflicts == null || document.BaseStock is { Valid: false } ||
            document.Conflicts.Any(conflict => conflict == null))
            throw new InvalidDataException("The Cargo 3 policy file format is unsupported. Use the exported Cargo 3 JSON.");
        ValidatePolicyRows(document.Actors, document.Rules);
        var keys = document.Actors.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        ValidateDistrictRules(document.DistrictRules, keys);
        var ruled = document.Rules.Select(row => (row.Owner, row.Goods)).ToHashSet();
        if (document.Rules.Any(rule => !keys.Contains(rule.Owner) || RulePartners(rule).Any(key => !keys.Contains(key))) ||
            document.Removed.Any(row => row == null || !keys.Contains(row.Owner) || !CanonicalGoods(row.Goods) ||
                !ruled.Add((row.Owner, row.Goods))))
            throw new InvalidDataException("The policy file has building references without identity information.");
    }

    private static void ValidateOverrides(PolicyOverrides overrides)
    {
        if (overrides?.Format != 1 || overrides.Actors == null || overrides.Rules == null || overrides.Removed == null ||
            overrides.Removed.Any(row => row == null || string.IsNullOrEmpty(row.Owner) || !CanonicalGoods(row.Goods)))
            throw new InvalidDataException("The saved local policy format is unsupported.");
        ValidatePolicyRows(overrides.Actors, overrides.Rules);
        if (overrides.DistrictRules != null)
            ValidateDistrictRules(overrides.DistrictRules);
    }

    private static void ValidatePolicyRows(IEnumerable<PolicyActor> actors, IEnumerable<PolicyRule> rules)
    {
        var actorKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in actors)
            if (row == null || string.IsNullOrEmpty(row.Key) || !actorKeys.Add(row.Key) ||
                (string.IsNullOrEmpty(row.Prefab) &&
                    !(row.VerifiedSavePosition && !string.IsNullOrEmpty(row.Kind) && !string.IsNullOrEmpty(row.District))) ||
                float.IsNaN(row.X) || float.IsNaN(row.Z) || Math.Abs((double)row.X) >= int.MaxValue ||
                Math.Abs((double)row.Z) >= int.MaxValue)
                throw new InvalidDataException("A policy building has an invalid or duplicate identity.");
        var ruleKeys = new HashSet<(string, string)>();
        foreach (var row in rules)
            if (row == null || string.IsNullOrEmpty(row.Owner) || !CanonicalGoods(row.Goods) ||
                !ruleKeys.Add((row.Owner, row.Goods)) || row.BuyMode is < 0 or > 6 || row.SellMode is < 0 or > 6 ||
                row.BuySource is < 0 or > 2 || row.SellConsumerMode is < 0 or > 2 ||
                row.StockOverride is { Valid: false } ||
                !ValidTiers(row.BuyPartnerTiers) || !ValidTiers(row.SellPartnerTiers) ||
                !ValidTiers(row.BuyDistrictTiers) || !ValidTiers(row.SellDistrictTiers) ||
                !ValidList(row.BuyDeniedPartners) || !ValidList(row.SellDeniedPartners) ||
                !ValidList(row.BuyDeniedDistricts) || !ValidList(row.SellDeniedDistricts))
                throw new InvalidDataException("A policy rule is invalid or duplicated.");
    }

    private static bool ValidTiers(string[][] entries) => entries != null && entries.All(ValidList);
    private static bool ValidList(string[] entries) => entries != null && !entries.Any(string.IsNullOrWhiteSpace);
    private static bool CanonicalGoods(string goods) => goods == "*" || TryGoods(goods, out var resource) && resource.ToString() == goods;
}
