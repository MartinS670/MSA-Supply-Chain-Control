using System;
using System.Collections.Generic;
using Game.Buildings;
using Game.Companies;
using Game.Objects;
using Unity.Collections;
using Unity.Entities;

namespace Cargo3.Briar;

internal static class PolicyPrefabUpgrade
{
    private const float MaximumDistance = 0.05f;
    private const string AgricultureWarehouse = "SpecializedIndustrialStorageAgricultureWarehousesAgriculture";

    internal static bool SamePosition(float squaredDistance) => squaredDistance <= MaximumDistance * MaximumDistance;

    internal static bool Equivalent(string expected, string actual, string role)
    {
        if (role is not ("Commercial" or "Warehouse") || string.IsNullOrEmpty(expected) ||
            string.IsNullOrEmpty(actual) || expected == actual)
            return false;

        int oldLevel = LevelMarker(expected);
        int newLevel = LevelMarker(actual);
        if (oldLevel < 0 || newLevel < 0 ||
            !expected.AsSpan(oldLevel + 4).SequenceEqual(actual.AsSpan(newLevel + 4)))
            return false;

        var oldFamily = expected.AsSpan(0, oldLevel);
        var newFamily = actual.AsSpan(0, newLevel);
        if (role == "Warehouse")
            return IsAgricultureWarehouse(oldFamily) && IsAgricultureWarehouse(newFamily);

        if (oldFamily.SequenceEqual(newFamily))
            return oldFamily.StartsWith("NA_Mixed".AsSpan(), StringComparison.Ordinal) ||
                   oldFamily.StartsWith("EU_Mixed".AsSpan(), StringComparison.Ordinal) ||
                   oldFamily.StartsWith("NA_Commercial".AsSpan(), StringComparison.Ordinal) ||
                   oldFamily.StartsWith("EU_Commercial".AsSpan(), StringComparison.Ordinal);

        // Cargo2 matched customers at the same site by business type. Keep that identity
        // across numbered commercial models within the same region, density and footprint.
        return SameNumberedCommercialFamily(oldFamily, newFamily);
    }

    private static bool SameNumberedCommercialFamily(ReadOnlySpan<char> expected, ReadOnlySpan<char> actual)
    {
        if (expected.Length != actual.Length || !HasVariantNumber(expected) || !HasVariantNumber(actual))
            return false;
        var family = expected[..^2];
        return family.SequenceEqual(actual[..^2]) &&
            (family.SequenceEqual("NA_CommercialHigh".AsSpan()) || family.SequenceEqual("EU_CommercialHigh".AsSpan()) ||
             family.SequenceEqual("NA_CommercialLow".AsSpan()) || family.SequenceEqual("EU_CommercialLow".AsSpan()));
    }

    private static bool HasVariantNumber(ReadOnlySpan<char> family) => family.Length > 2 &&
        family[^2] is >= '0' and <= '9' && family[^1] is >= '0' and <= '9';

    private static bool IsAgricultureWarehouse(ReadOnlySpan<char> family) =>
        family.SequenceEqual((AgricultureWarehouse + "01").AsSpan()) ||
        family.SequenceEqual((AgricultureWarehouse + "02").AsSpan());

    private static int LevelMarker(string prefab)
    {
        int marker = prefab.LastIndexOf("_L", StringComparison.Ordinal);
        if (marker <= 0 || marker + 7 > prefab.Length || prefab[marker + 2] is < '1' or > '5' ||
            prefab[marker + 3] != '_')
            return -1;

        var footprint = prefab.AsSpan(marker + 4);
        int separator = footprint.IndexOf('x');
        return separator > 0 && ValidDimension(footprint[..separator]) && ValidDimension(footprint[(separator + 1)..])
            ? marker : -1;
    }

    private static bool ValidDimension(ReadOnlySpan<char> digits) => digits.Length is 1 or 2 &&
        digits[0] is >= '1' and <= '9' && (digits.Length == 1 || digits[1] is >= '0' and <= '9');
}

internal sealed class PolicyBuildingMatches<T>
{
    private readonly Dictionary<string, T> exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, T> equivalent = new(StringComparer.Ordinal);
    private readonly HashSet<string> ambiguousExact = new(StringComparer.Ordinal);
    private readonly HashSet<string> ambiguousEquivalent = new(StringComparer.Ordinal);
    private readonly HashSet<T> exactProperties = new();
    private readonly Dictionary<T, string> equivalentOwners = new();
    private readonly HashSet<T> disputedProperties = new();

    internal void Record(string key, T property, bool exactMatch)
    {
        if (exactMatch)
        {
            RecordCandidate(exact, ambiguousExact, key, property);
            exactProperties.Add(property);
            return;
        }

        RecordCandidate(equivalent, ambiguousEquivalent, key, property);
        if (!equivalentOwners.TryAdd(property, key) && equivalentOwners[property] != key)
            disputedProperties.Add(property);
    }

    internal Dictionary<string, T> Resolve(List<string> upgraded)
    {
        var result = new Dictionary<string, T>(exact.Count + equivalent.Count, StringComparer.Ordinal);
        foreach (var pair in exact)
            if (!ambiguousExact.Contains(pair.Key))
                result.Add(pair.Key, pair.Value);
        foreach (var pair in equivalent)
        {
            if (exact.ContainsKey(pair.Key) || ambiguousEquivalent.Contains(pair.Key) ||
                exactProperties.Contains(pair.Value) || disputedProperties.Contains(pair.Value))
                continue;
            result.Add(pair.Key, pair.Value);
            upgraded?.Add(pair.Key);
        }
        return result;
    }

    private static void RecordCandidate(Dictionary<string, T> values, HashSet<string> ambiguous, string key, T property)
    {
        if (!values.TryAdd(key, property) && !EqualityComparer<T>.Default.Equals(values[key], property))
            ambiguous.Add(key);
    }
}

internal static partial class BriarRuntime
{
    private const float MatchDistance = 1.5f;
    private const int CellSize = 4;

    private static (int, int) Cell(float x, float z) =>
        ((int)Math.Floor(x / CellSize), (int)Math.Floor(z / CellSize));

    private static Dictionary<string, Entity> MatchBuildings(PolicyActor[] rows, NativeArray<Entity> buildings,
        List<string> upgraded = null)
    {
        if (rows.Length == 0)
            return new Dictionary<string, Entity>(StringComparer.Ordinal);
        var matches = new PolicyBuildingMatches<Entity>();
        var byPosition = new Dictionary<(int, int), List<PolicyActor>>();
        foreach (var row in rows)
        {
            var low = Cell(row.X - MatchDistance, row.Z - MatchDistance);
            var high = Cell(row.X + MatchDistance, row.Z + MatchDistance);
            for (int x = low.Item1; x <= high.Item1; x++)
            for (int z = low.Item2; z <= high.Item2; z++)
            {
                if (!byPosition.TryGetValue((x, z), out var possible))
                    byPosition.Add((x, z), possible = new List<PolicyActor>());
                possible.Add(row);
            }
        }

        foreach (var entity in buildings)
        {
            var position = em.GetComponentData<Transform>(entity).m_Position;
            if (!byPosition.TryGetValue(Cell(position.x, position.z), out var candidates))
                continue;
            string prefab = null, district = null, role = null;
            foreach (var row in candidates)
            {
                var dx = position.x - row.X;
                var dz = position.z - row.Z;
                float squared = dx * dx + dz * dz;
                bool hasPrefab = !string.IsNullOrEmpty(row.Prefab);
                float limit = hasPrefab ? MatchDistance : 0.20f;
                if (squared > limit * limit)
                    continue;
                bool exact = hasPrefab
                    ? MatchesPrefab(entity, prefab ??= PrefabName(entity), row.Prefab)
                    : (role ??= UiRegistration.UiRoleFor(em, entity)) == row.Kind;
                if (!exact && (!PolicyPrefabUpgrade.SamePosition(squared) ||
                    !PolicyPrefabUpgrade.Equivalent(row.Prefab, prefab, row.Kind) ||
                    !MatchesUpgradeRole(entity, row.Kind, role ??= UiRegistration.UiRoleFor(em, entity))))
                    continue;
                if (!string.IsNullOrEmpty(row.District) &&
                    !string.Equals(row.District, district ??= Name(District(entity)), StringComparison.OrdinalIgnoreCase))
                    continue;
                matches.Record(row.Key, entity, exact);
            }
        }
        return matches.Resolve(upgraded);
    }

    private static bool MatchesUpgradeRole(Entity entity, string expected, string actual)
    {
        if (actual == expected)
            return true;
        // A vacant property still has its building type before a company moves in.
        if (UiActors.Company(em, entity) != Entity.Null)
            return false;
        return expected == "Commercial"
            ? actual == "" && em.HasComponent<CommercialProperty>(entity)
            : expected == "Warehouse" && (actual is "" or "Industry") && em.HasComponent<StorageProperty>(entity);
    }

    private static bool MatchesPrefab(Entity property, string prefab, string expected)
    {
        if (prefab == expected)
            return true;
        if (!em.HasBuffer<Renter>(property))
            return false;
        var renters = em.GetBuffer<Renter>(property, true);
        for (int i = 0; i < renters.Length; i++)
        {
            var actor = renters[i].m_Renter;
            if (em.HasComponent<CompanyData>(actor) && PrefabName(actor) == expected)
                return true;
        }
        return false;
    }
}
