using System;
using System.IO;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Unity.Entities;

namespace Cargo3.Briar;

// The isolated transaction trial is separate from both standard Backley runs.
internal sealed class NativeFreeStorageTrial
{
    private static readonly Guid VerifiedImportController = new("ab34fae4-bb6d-4625-b567-a67281ef0a2b");
    private readonly World world;
    private readonly BookingBudget budget;
    private readonly ComponentTypeSet consumedComponents = new(
        ComponentType.ReadWrite<StorageTransfer>(), ComponentType.ReadWrite<PathInformation>(),
        ComponentType.ReadWrite<PathElement>());
    private string session;
    private bool ready;
    private Func<SetupTargetType, Entity, Entity, Resource, int, bool> importPolicy;

    internal NativeFreeStorageTrial(World world, BookingBudget budget) => (this.world, this.budget) = (world, budget);

    internal void Arm()
    {
        ready = false;
        importPolicy = null;
        session = DiagnosticStages.FreeStorageTrialRequested();
    }

    internal void Validate()
    {
        if (session == null)
            return;
        if (!NativeFreeStoragePath.Verified || world.GetExistingSystemManaged<ResourceBuyerSystem>() is not { Enabled: true })
        {
            DiagnosticStages.Mark("FREE_STORAGE_TRIAL_UNAVAILABLE", "Requires the verified game and its native buyer.");
            return;
        }
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = assembly.GetName().Name;
            if (string.Equals(name, "RealisticPathFinding", StringComparison.OrdinalIgnoreCase))
            {
                DiagnosticStages.Mark("FREE_STORAGE_TRIAL_UNAVAILABLE", "Requires RPF to be absent from the trial playset.");
                return;
            }
            if (name != "EXPIMPTradeController")
                continue;
            if (assembly.ManifestModule.ModuleVersionId != VerifiedImportController ||
                (importPolicy = ImportPolicyBridge.Bind(message => Mod.Log.Warn(message))) == null)
            {
                DiagnosticStages.Mark("FREE_STORAGE_TRIAL_UNAVAILABLE", "Requires the verified import/export controller if loaded.");
                return;
            }
        }
        ready = true;
        DiagnosticStages.Mark("FREE_STORAGE_TRIAL_ARMED", $"session={session}");
    }

    internal bool Applies(Entity seller, Entity buyer) => ready && DiagnosticStages.FullTestActive &&
        BriarRuntime.IsExportReplay && NativeFreeStoragePath.IsFreeStorage(budget.Manager, seller) &&
        NativeFreeStoragePath.IsFreeStorage(budget.Manager, buyer);

    internal bool TryCommit(Entity carrier, Entity seller, Entity buyer, Resource goods, int original,
        int amount, PathInformation path, out NativeFreeStoragePath.Plan plan, out string reason)
    {
        plan = null;
        int signed = original < 0 ? -amount : amount;
        Entity partner = signed < 0 ? seller : buyer;
        reason = "free_storage_controller_denied";
        if (importPolicy?.Invoke(SetupTargetType.StorageTransfer, carrier, partner, goods, signed) == true)
            return false;

        var manager = budget.Manager;
        reason = "free_storage_path_missing";
        if (!manager.HasBuffer<PathElement>(carrier) ||
            !NativeFreeStoragePath.TryPrepare(manager, carrier, path, manager.GetBuffer<PathElement>(carrier, true), goods,
                signed, (actor, resource) => budget.BeforeDirectStorage(actor, resource, seller, buyer, amount),
                out plan, out reason))
            return false;

        // Both buffer updates and removal happen on the main thread before the
        // next native TransferJob, with one structural change for all path state.
        NativeFreeStoragePath.Commit(manager, plan, () =>
        {
            var request = manager.GetComponentData<StorageTransfer>(carrier);
            var pending = manager.GetComponentData<PathInformation>(carrier);
            if (request.m_Resource != goods || request.m_Amount != original || pending.m_State != path.m_State ||
                pending.m_Origin != path.m_Origin || pending.m_Destination != path.m_Destination)
                throw new InvalidOperationException("The storage order changed before consumption.");
            manager.RemoveComponent(carrier, consumedComponents);
            if (manager.HasComponent<StorageTransfer>(carrier))
                throw new InvalidOperationException("The storage order was not consumed.");
        });
        reason = "free_storage_committed";
        return true;
    }

    internal void RecordCommit(NativeFreeStoragePath.Plan plan)
    {
        budget.CompleteDirectStorage(plan);
        world.GetExistingSystemManaged<NativeTradeGate>()?.ObserveDirectStorageCommit(plan.Origin, plan.Destination, plan.Goods);
    }
}
