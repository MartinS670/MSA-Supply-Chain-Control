using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Game;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Unity.Entities;

namespace Cargo3.Briar;

internal static class BuyerCompatibility
{
    private const string RpfAssembly = "RealisticPathFinding";
    private const string RpfBuyer = "RealisticPathFinding.Systems.RPFResourceBuyerSystem";
    private static readonly Guid VerifiedRpf = new("e2c2fdef-cc57-419e-8012-1f053bc4a07f");
    private static readonly ConditionalWeakTable<World, Binding> Bindings = new();
    internal static string Status { get; private set; } = "Load a city to check";

    internal sealed class Binding
    {
        internal GameSystemBase Consumer;
        internal GameSystemBase ObservedRpfBuyer;
        internal ResourceBuyerSystem Vanilla;
        internal Func<SetupTargetType, Entity, Entity, Resource, int, bool> ImportRestriction;
        internal bool RegistrationAttempted;
        internal bool Bound;
        internal bool Active;
        internal bool MultipleBuyers;

        internal bool CanAuthorize => Active && Bound && Consumer is { Enabled: true } && Vanilla is not { Enabled: true };
        internal bool CanAuthorizeVanilla => !MultipleBuyers && Vanilla is { Enabled: true } &&
            ObservedRpfBuyer is not { Enabled: true } && Consumer is not { Enabled: true };

        internal bool BlocksImport(Entity buyer, Entity seller, Resource goods, int quantity) =>
            ImportRestriction?.Invoke(SetupTargetType.ResourceSeller, buyer, seller, goods, quantity) == true;
    }

    internal static Binding For(World world) => Bindings.GetValue(world, _ => new Binding());

    internal static bool IsVerifiedRpfType(Type type)
    {
        if (type.FullName != RpfBuyer || type.Assembly.GetName().Name != RpfAssembly)
            return false;
        Guid module = type.Module.ModuleVersionId;
        return module == VerifiedRpf || module == VerifiedRpf098 || module == VerifiedRpf099;
    }

    internal static void Reset(World world)
    {
        if (Bindings.TryGetValue(world, out var binding))
            binding.Active = false;
        Status = "Load a city to check";
    }

    internal static void Bind(World world)
    {
        var binding = For(world);
        binding.Active = false;
        binding.MultipleBuyers = false;
        binding.ObservedRpfBuyer = null;
        binding.Vanilla = world.GetExistingSystemManaged<ResourceBuyerSystem>();
        GameSystemBase buyer = null;
        foreach (var item in world.Systems)
        {
            if (item is not GameSystemBase { Enabled: true } system || system.GetType().FullName != RpfBuyer)
                continue;
            if (buyer != null || binding.Vanilla is { Enabled: true })
            {
                binding.MultipleBuyers = true;
                Report("multiple_active_buyers");
                return;
            }
            buyer = system;
            binding.ObservedRpfBuyer = system;
        }

        if (buyer == null)
        {
            Report(binding.Vanilla is { Enabled: true } ? "vanilla" : "no_known_active_buyer");
            return;
        }

        var type = buyer.GetType();
        string module = $"module_mvid={type.Module.ModuleVersionId:D}";
        if (!IsVerifiedRpfType(type) ||
            buyer.GetUpdateInterval(SystemUpdatePhase.GameSimulation) != 16)
        {
            Report("unsupported_rpf_buyer", module);
            return;
        }

        binding.ImportRestriction = ImportPolicyBridge.Bind(message => Mod.Log.Warn(message));
        bool controllerLoaded = AppDomain.CurrentDomain.GetAssemblies()
            .Any(assembly => assembly.GetName().Name == "EXPIMPTradeController");
        if (controllerLoaded && binding.ImportRestriction == null)
        {
            Report("rpf_import_check_unavailable", module);
            return;
        }

        if (binding.RegistrationAttempted)
        {
            binding.Active = binding.Bound && ReferenceEquals(binding.Consumer, buyer);
            Report(binding.Active ? "rpf_bound" : "rpf_registration_requires_restart", module);
            return;
        }

        try
        {
            var updates = world.GetExistingSystemManaged<UpdateSystem>();
            if (updates == null)
                throw new InvalidOperationException("The game update system is unavailable.");
            var before = FindRegistration("UpdateBefore").MakeGenericMethod(typeof(BookingRpfBuyerBefore), type);
            var after = FindRegistration("UpdateAfter").MakeGenericMethod(typeof(BookingRpfBuyerAfter), type);
            binding.Consumer = buyer;
            binding.RegistrationAttempted = true;
            object[] phase = { SystemUpdatePhase.GameSimulation };
            before.Invoke(updates, phase);
            after.Invoke(updates, phase);
            binding.Bound = binding.Active = true;
            Report("rpf_bound", module);
        }
        catch (Exception error)
        {
            Report("rpf_registration_failed", module);
            Mod.Log.Warn($"Cargo 3 could not attach to the RPF purchase system: {error.GetBaseException().Message}");
        }
    }

    private static MethodInfo FindRegistration(string name) => typeof(UpdateSystem)
        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .Single(method => method.Name == name && method.IsGenericMethodDefinition &&
            method.GetGenericArguments().Length == 2 && method.GetParameters() is { Length: 1 } parameters &&
            parameters[0].ParameterType == typeof(SystemUpdatePhase));

    private static void Report(string status, string detail = "")
    {
        Status = status switch
        {
            "vanilla" => "Game purchase system",
            "rpf_bound" => "Realistic Pathfinding purchase system",
            "multiple_active_buyers" => "Purchase control inactive: multiple buyer systems",
            "unsupported_rpf_buyer" => "Purchase control inactive: unverified RPF version",
            "rpf_import_check_unavailable" => "Purchase control inactive: RPF import rule check unavailable",
            "rpf_registration_requires_restart" or "rpf_registration_failed" => "Purchase control inactive: RPF could not be attached",
            _ => "Purchase control inactive: no supported buyer system"
        };
        DiagnosticStages.Mark("BUYER_BINDING", $"status={status} {detail}".TrimEnd());
    }

    private static readonly Guid VerifiedRpf098 = new("ad9d4034-b842-4ad8-9c82-154fe31b4c1e");
    private static readonly Guid VerifiedRpf099 = new("25bb7bb7-6695-4270-8a7a-ee92ff5b2a85");
}

[DisableAutoCreation]
public sealed partial class BookingRpfBuyerBefore : BookingBeforeConsumer
{
    private BuyerCompatibility.Binding binding;
    private BuyerCompatibility.Binding Binding => binding ??= BuyerCompatibility.For(World);

    private protected override BookingConsumer Kind => BookingConsumer.Buyer;
    private protected override GameSystemBase Consumer => Binding.Consumer;
    private protected override bool CanAuthorize => Binding.CanAuthorize;
    private protected override bool HasIndependentImportPolicy => Binding.ImportRestriction != null;

    private protected override bool BlocksExternalPurchase(Entity buyer, Entity seller, Resource goods, int quantity) =>
        Binding.BlocksImport(buyer, seller, goods, quantity);
}

[DisableAutoCreation]
public sealed partial class BookingRpfBuyerAfter : BookingAfterConsumer<BookingRpfBuyerBefore> { }
