using System;
using System.Reflection;
using Game;
using Game.Simulation;
using Unity.Entities;

namespace Cargo3.Briar;

internal static class RoadDispatchCompatibility
{
    private const string RpfAssembly = "RealisticPathFinding";
    private const string RpfSpawner = "RealisticPathFinding.Systems.RPFTripNeededSystem";
    private static readonly Guid VerifiedRpf099 = new("25bb7bb7-6695-4270-8a7a-ee92ff5b2a85");

    internal static void Bind(World world)
    {
        var vanillaDispatch = world.GetExistingSystemManaged<PartialRoadDispatchSystem>();
        var rpfDispatch = world.GetExistingSystemManaged<RpfPartialRoadDispatchSystem>();
        vanillaDispatch?.BindSpawner(null, null, null);
        rpfDispatch?.BindSpawner(null, null, null);
        var vanilla = world.GetExistingSystemManaged<TripNeededSystem>();
        GameSystemBase replacement = null;
        foreach (var item in world.Systems)
        {
            if (item is not GameSystemBase { Enabled: true } system || system.GetType().FullName != RpfSpawner)
                continue;
            if (replacement != null || vanilla is { Enabled: true })
            {
                DiagnosticStages.Mark("ROAD_PARTIAL_SPAWNER", "status=multiple_spawners");
                return;
            }
            replacement = system;
        }

        if (replacement == null)
        {
            if (vanilla is { Enabled: true })
                vanillaDispatch?.BindSpawner(vanilla, null, () => vanilla.debugDisableSpawning);
            DiagnosticStages.Mark("ROAD_PARTIAL_SPAWNER", vanilla is { Enabled: true } ?
                "status=vanilla" : "status=no_verified_spawner");
            return;
        }

        var type = replacement.GetType();
        if (type.Assembly.GetName().Name != RpfAssembly || type.Module.ModuleVersionId != VerifiedRpf099 ||
            replacement.GetUpdateInterval(SystemUpdatePhase.GameSimulation) != 16)
        {
            DiagnosticStages.Mark("ROAD_PARTIAL_SPAWNER", $"status=unsupported_rpf module_mvid={type.Module.ModuleVersionId:D}");
            return;
        }
        try
        {
            var debugProperty = type.GetProperty("debugDisableSpawning", BindingFlags.Public | BindingFlags.Instance);
            if (debugProperty?.PropertyType != typeof(bool) || debugProperty.GetMethod == null)
                throw new MissingMethodException(type.FullName, "get_debugDisableSpawning");
            var debugDisabled = (Func<bool>)debugProperty.GetMethod.CreateDelegate(typeof(Func<bool>), replacement);
            rpfDispatch ??= world.GetOrCreateSystemManaged<RpfPartialRoadDispatchSystem>();
            if (!rpfDispatch.Registered)
            {
                var updates = world.GetExistingSystemManaged<UpdateSystem>() ??
                    throw new InvalidOperationException("The game update system is unavailable.");
                var register = FindBefore().MakeGenericMethod(typeof(RpfPartialRoadDispatchSystem), type);
                register.Invoke(updates, new object[] { SystemUpdatePhase.GameSimulation });
                rpfDispatch.Registered = true;
            }
            rpfDispatch.BindSpawner(replacement, vanilla, debugDisabled);
            DiagnosticStages.Mark("ROAD_PARTIAL_SPAWNER", $"status=rpf_bound module_mvid={type.Module.ModuleVersionId:D}");
        }
        catch (Exception error)
        {
            string reason = error.GetBaseException().Message;
            DiagnosticStages.Mark("ROAD_PARTIAL_SPAWNER", $"status=rpf_registration_failed reason={reason}");
            Mod.Log.Warn($"Cargo 3 could not attach to the RPF trip spawner: {reason}");
        }
    }

    private static MethodInfo FindBefore()
    {
        foreach (var method in typeof(UpdateSystem).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            if (method.Name == "UpdateBefore" && method.IsGenericMethodDefinition && method.GetGenericArguments().Length == 2 &&
                method.GetParameters() is { Length: 1 } parameters && parameters[0].ParameterType == typeof(SystemUpdatePhase))
                return method;
        throw new MissingMethodException(typeof(UpdateSystem).FullName, "UpdateBefore<T, TConsumer>");
    }
}
