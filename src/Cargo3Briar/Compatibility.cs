using System;
using System.Collections.Generic;

namespace Cargo3.Briar;

internal static class Compatibility
{
    private static readonly (string Assembly, string Label)[] Integrations = {
        ("MSAStorageCapacity", "MSA Storage Capacity"),
        ("EXPIMPTradeController", "MSA Import / Export"),
        ("MSA.Rail", "MSA Rail"),
        ("ChangeCompany", "Change Company")
    };

    internal static string Status { get; private set; } = "Load a city to check";

    internal static void InspectLoadedAssemblies()
    {
        var loaded = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var identity = assembly.GetName();
            loaded[identity.Name] = identity.Version;
        }

        var detected = new List<string>(Integrations.Length);
        foreach (var integration in Integrations)
            if (loaded.TryGetValue(integration.Assembly, out var version))
                detected.Add(version == new Version(0, 0, 0, 0) ? integration.Label : $"{integration.Label} {version}");

        Status = detected.Count > 0 ? string.Join(" · ", detected) : "No companion mods detected";
        DiagnosticStages.Mark("COMPANION_MODS", Status);
    }

    internal static bool Cargo2Loaded()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (string.Equals(assembly.GetName().Name, "Cargo2Sprint1", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
