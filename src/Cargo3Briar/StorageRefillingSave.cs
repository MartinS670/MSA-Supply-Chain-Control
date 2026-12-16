using System;
using System.Collections.Generic;
using System.Linq;
using Game.Economy;
using Unity.Entities;

namespace Cargo3.Briar;

internal static partial class BriarRuntime
{
    private static HashSet<(string Owner, Resource Goods)> restoredRefills;

    internal static void RestoreStorageRefilling(StorageRefillingEntry[] state)
    {
        restoredRefills = state == null ? null : new();
        if (state == null)
            return;
        foreach (var entry in state)
            if (entry != null && !string.IsNullOrEmpty(entry.Owner) &&
                TryGoods(entry.Goods, out var goods) && goods != Resource.NoResource)
                restoredRefills.Add((entry.Owner, goods));
    }

    internal static bool TryGetSavedStorageRefilling(Entity property, Resource goods, out bool active)
    {
        active = restoredRefills != null && ActorKeys.TryGetValue(property, out var key) && restoredRefills.Contains((key, goods));
        return restoredRefills != null;
    }

    internal static StorageRefillingEntry[] StorageRefillingForSave(IEnumerable<(Entity Property, Resource Goods)> running)
    {
        var state = running == null ? restoredRefills : MappedRefills(running);
        return state?.OrderBy(row => row.Owner, StringComparer.Ordinal).ThenBy(row => row.Goods)
            .Select(row => new StorageRefillingEntry(row.Owner, row.Goods.ToString())).ToArray();
    }

    private static HashSet<(string Owner, Resource Goods)> MappedRefills(IEnumerable<(Entity Property, Resource Goods)> running)
    {
        var state = new HashSet<(string, Resource)>();
        foreach (var row in running)
            if (ActorKeys.TryGetValue(row.Property, out var owner))
                state.Add((owner, row.Goods));
        return state;
    }
}
