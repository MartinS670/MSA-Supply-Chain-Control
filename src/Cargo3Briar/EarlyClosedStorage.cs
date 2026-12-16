using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Item = Game.Simulation.PathfindSetupSystem.SetupListItem;

namespace Cargo3.Briar;

/// <summary>Prevents an explicit, closed storage purchase from generating candidate targets.</summary>
public static class EarlyClosedStorage
{
    private const BindingFlags InstancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;
    private const string PatchId = "MSA.Cargo3.EarlyClosedStorage";
    private static readonly long[] Counters = new long[11];
    private static readonly Dictionary<Entity, int> ClosedActions = new();
    private static readonly HashSet<Entity> TradeEndpoints = new();
    private static readonly HashSet<Entity> FixedEndpoints = new();
    private static readonly List<Item> OriginalRows = new();
    private static readonly List<Item> ClosedRows = new();
    private static readonly Func<Item, bool> IsMarked = Marked;

    private static readonly FieldInfo SetupList = typeof(PathfindSetupSystem).GetField("m_SetupList", InstancePrivate);
    private static readonly MethodInfo SetupUpdate = typeof(PathfindSetupSystem).GetMethod("OnUpdate", InstancePrivate,
        null, Type.EmptyTypes, null);
    private static readonly MethodInfo NativeDispatch = typeof(PathfindSetupSystem).GetMethod("FindTargets", InstancePrivate,
        null, new[] { typeof(int), typeof(int) }, null);
    private static readonly MethodInfo BeforeJobs = typeof(EarlyClosedStorage).GetMethod(nameof(Prepare), StaticPrivate);
    private static readonly MethodInfo DispatchJobs = typeof(EarlyClosedStorage).GetMethod(nameof(Dispatch), StaticPrivate);

    private static Action<PathfindSetupSystem, int, int> findTargets;
    private static PathfindSetupSystem batchOwner;
    private static int batchRevision, typedFirst, typedEnd, activeEnd;
    private static bool hasPlan;
    private static bool dispatched;
    private static bool rewritten;
    private static bool captureEnabled;
    private static object harmony;
    private static MethodInfo unpatch, getPatchInfo, transpiler;
    private static Type instructionType;

    public static string Status { get; private set; } = "waiting_for_city";
    public static bool CaptureEnabled
    {
        get => captureEnabled;
        set
        {
            if (captureEnabled == value)
                return;
            captureEnabled = value;
            Array.Clear(Counters, 0, Counters.Length);
        }
    }

    /// <summary>
    /// Main-thread measurement counters: early checks, late closed requests,
    /// committed early stops, nonempty closed buffers, candidates in those buffers,
    /// early Stopwatch ticks, hook faults, fully skipped native groups, verified
    /// early stops and early or late candidate violations.
    /// </summary>
    public static long[] Drain()
    {
        var values = (long[])Counters.Clone();
        Array.Clear(Counters, 0, Counters.Length);
        return values;
    }

    internal static void ResetCity()
    {
        ClearBatch();
        Array.Clear(Counters, 0, Counters.Length);
    }

    private static void ClearBatch()
    {
        hasPlan = false;
        dispatched = false;
        batchOwner = null;
        ClosedActions.Clear();
        TradeEndpoints.Clear();
        FixedEndpoints.Clear();
        OriginalRows.Clear();
        ClosedRows.Clear();
    }

    internal static void Install()
    {
        if (!GameCompatibility.Verified || SetupList?.FieldType != typeof(NativeList<Item>) ||
            SetupUpdate?.ReturnType != typeof(void) || NativeDispatch?.ReturnType != typeof(void))
        {
            Status = "unsupported_game";
            return;
        }
        // Reuse the game's loaded mod dependency. No private copy of Harmony
        // is loaded, since other mods on the playset may already depend on it.
        Type harmonyType = null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != "0Harmony")
                continue;
            harmonyType = assembly.GetType("HarmonyLib.Harmony", throwOnError: false);
            if (harmonyType != null)
                break;
        }
        if (harmonyType == null)
        {
            Status = "missing_harmony";
            return;
        }

        try
        {
            if (harmony != null)
            {
                if (HasConflictingPatch())
                {
                    Detach();
                    Disable("conflicting_hook");
                }
                return;
            }
            getPatchInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static, null,
                new[] { typeof(MethodBase) }, null) ?? throw new MissingMethodException("Harmony.GetPatchInfo");
            if (HasConflictingPatch())
            {
                Status = "conflicting_hook";
                return;
            }
            Type harmonyMethod = harmonyType.Assembly.GetType("HarmonyLib.HarmonyMethod", throwOnError: true);
            instructionType = harmonyType.Assembly.GetType("HarmonyLib.CodeInstruction", throwOnError: true);
            MethodInfo patch = null;
            int transpilerIndex = -1;
            foreach (MethodInfo method in harmonyType.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (method.Name != "Patch")
                    continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length == 0 || parameters[0].ParameterType != typeof(MethodBase))
                    continue;
                int index = Array.FindIndex(parameters, parameter =>
                    parameter.Name == "transpiler" && parameter.ParameterType == harmonyMethod);
                if (index < 1)
                    continue;
                patch = method;
                transpilerIndex = index;
                break;
            }
            if (patch == null)
                throw new MissingMethodException("Harmony.Patch with transpiler");
            unpatch = harmonyType.GetMethod("Unpatch", BindingFlags.Instance | BindingFlags.Public, null,
                new[] { typeof(MethodBase), typeof(MethodInfo) }, null) ?? throw new MissingMethodException("Harmony.Unpatch");
            findTargets = (Action<PathfindSetupSystem, int, int>)NativeDispatch.CreateDelegate(
                typeof(Action<PathfindSetupSystem, int, int>));
            harmony = Activator.CreateInstance(harmonyType, PatchId);
            // Harmony may call the factory again when rebuilding the patch. It
            // returns a correctly typed transpiler without embedding Harmony's
            // own assembly identity into Cargo.
            transpiler = typeof(EarlyClosedStorage).GetMethod(nameof(MakeTranspiler),
                BindingFlags.Public | BindingFlags.Static);
            var arguments = new object[patch.GetParameters().Length];
            arguments[0] = SetupUpdate;
            arguments[transpilerIndex] = Activator.CreateInstance(harmonyMethod, transpiler);
            rewritten = false;
            patch.Invoke(harmony, arguments);
            if (!rewritten)
                throw new InvalidOperationException("The native setup rewrite did not match exactly.");
            Status = "ready";
            Mod.Log.Info("Cargo 3 early storage-buy guard attached.");
        }
        catch (Exception error)
        {
            Detach();
            Disable($"unavailable: {error.GetBaseException().Message}");
        }
    }

    private static bool HasConflictingPatch()
    {
        object setup = getPatchInfo.Invoke(null, new object[] { SetupUpdate });
        if (HasForeignPatch(setup, "Transpilers"))
            return true;
        object dispatch = getPatchInfo.Invoke(null, new object[] { NativeDispatch });
        // Omitting an entire candidate group must not omit another mod's
        // installed callback on that group.
        return HasForeignPatch(dispatch, "Prefixes") || HasForeignPatch(dispatch, "Postfixes") ||
            HasForeignPatch(dispatch, "Transpilers") || HasForeignPatch(dispatch, "Finalizers");
    }

    private static bool HasForeignPatch(object info, string kind)
    {
        if (info == null)
            return false;
        var list = info.GetType().GetField(kind)?.GetValue(info) as IEnumerable ??
            info.GetType().GetProperty(kind)?.GetValue(info) as IEnumerable ??
            throw new MissingFieldException("Harmony patch information", kind);
        foreach (object patch in list)
            if (patch?.GetType().GetField("owner")?.GetValue(patch) as string != PatchId)
                return true;
        return false;
    }

    internal static void Uninstall()
    {
        ClearBatch();
        CaptureEnabled = false;
        Detach();
        Status = "inactive";
    }

    private static void Detach()
    {
        if (harmony == null)
            return;
        try
        {
            if (unpatch != null && transpiler != null)
                unpatch.Invoke(harmony, new object[] { SetupUpdate, transpiler });
        }
        catch (Exception error)
        {
            Mod.Log.Warn($"Cargo 3 could not detach its early storage hook: {error.GetBaseException().Message}");
        }
        finally
        {
            harmony = null;
        }
    }

    private static void Disable(string status)
    {
        Status = status;
        if (captureEnabled)
            Counters[6]++;
        DiagnosticStages.Mark("EARLY_STORAGE_UNAVAILABLE", status);
        Mod.Log.Warn($"Cargo 3 early storage guard disabled: {status}");
    }

    public static MethodInfo MakeTranspiler(MethodBase original)
    {
        Type sequence = typeof(IEnumerable<>).MakeGenericType(instructionType);
        var method = new DynamicMethod("Cargo3EarlyStorageTranspiler", sequence, new[] { sequence },
            typeof(EarlyClosedStorage), skipVisibility: true);
        method.DefineParameter(1, ParameterAttributes.None, "instructions");
        var builder = method.GetILGenerator();
        builder.Emit(OpCodes.Ldarg_0);
        builder.Emit(OpCodes.Call, typeof(EarlyClosedStorage).GetMethod(nameof(Rewrite), StaticPrivate));
        builder.Emit(OpCodes.Castclass, sequence);
        builder.Emit(OpCodes.Ret);
        return method;
    }

    private static IEnumerable Rewrite(IEnumerable instructions)
    {
        FieldInfo opcode = instructionType.GetField("opcode") ?? throw new MissingFieldException("CodeInstruction.opcode");
        FieldInfo operand = instructionType.GetField("operand") ?? throw new MissingFieldException("CodeInstruction.operand");
        var code = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(instructionType));
        var nativeCalls = new List<object>(2);
        int sortIndex = -1;
        int sortCount = 0;
        foreach (object instruction in instructions)
        {
            if ((OpCode)opcode.GetValue(instruction) == OpCodes.Call && operand.GetValue(instruction) is MethodInfo method)
            {
                if (method.Equals(NativeDispatch))
                    nativeCalls.Add(instruction);
                else if (method.Name == "Sort" && method.DeclaringType == typeof(NativeSortExtension) &&
                    method.IsGenericMethod && method.GetGenericArguments() is { Length: 1 } arguments &&
                    arguments[0] == typeof(Item))
                {
                    sortIndex = code.Count;
                    sortCount++;
                }
            }
            code.Add(instruction);
        }
        if (sortCount != 1 || nativeCalls.Count != 2 || sortIndex < 0 ||
            code.IndexOf(nativeCalls[0]) <= sortIndex || code.IndexOf(nativeCalls[1]) <= sortIndex)
        {
            rewritten = false;
            if (Status == "ready")
                Disable("setup_rewrite_conflict");
            return code;
        }

        object loadThis = Activator.CreateInstance(instructionType, OpCodes.Ldarg_0, null);
        object prepare = Activator.CreateInstance(instructionType, OpCodes.Call, BeforeJobs);
        code.Insert(sortIndex + 1, loadThis);
        code.Insert(sortIndex + 2, prepare);
        foreach (object call in nativeCalls)
            operand.SetValue(call, DispatchJobs);
        rewritten = true;
        return code;
    }

    internal static bool IsStoragePurchase(Item row)
    {
        var target = row.m_Target;
        ulong resource = (ulong)target.m_Resource;
        return target.m_Type == SetupTargetType.StorageTransfer && row.m_ActionStart &&
            row.m_Owner != Entity.Null && target.m_Entity == row.m_Owner &&
            resource != 0 && (resource & (resource - 1)) == 0 && target.m_Resource != Resource.Money &&
            target.m_Value < 0 && target.m_Value != int.MinValue;
    }

    // Only the exact branch found to be closed by the existing effective rule
    // may use the early path. The current native component is checked below.
    private static bool IsClosed(Item row, Entity property)
    {
        return IsStoragePurchase(row) && BriarRuntime.HasClosedStoragePurchase(property, row.m_Target.m_Resource);
    }

    internal static void Prepare(PathfindSetupSystem setup)
    {
        ClearBatch();
        if (Status != "ready" || !rewritten ||
            !DiagnosticStages.TradeGateEnabled || !PilotPolicies.IsReady || !BriarRuntime.HasTradeWork)
            return;

        long start = captureEnabled ? Stopwatch.GetTimestamp() : 0;
        try
        {
            if (SetupList.GetValue(setup) is not NativeList<Item> rows || !rows.IsCreated || rows.Length == 0)
                return;
            var gate = setup.World.GetExistingSystemManaged<NativeTradeGate>();
            if (gate == null)
                return;
            var manager = setup.EntityManager;
            int first = 0;
            while (first < rows.Length && (int)rows[first].m_Target.m_Type < (int)SetupTargetType.StorageTransfer)
                first++;
            int end = first;
            while (end < rows.Length && rows[end].m_Target.m_Type == SetupTargetType.StorageTransfer)
            {
                var row = rows[end++];
                if (!IsStoragePurchase(row))
                    continue;
                if (captureEnabled)
                    Counters[0]++;
                var carrier = row.m_Owner;
                var property = BriarRuntime.Property(carrier);
                var target = row.m_Target;
                if (!IsClosed(row, property) || !gate.CanStopStorageSetup(carrier, property, target.m_Resource, target.m_Value) ||
                    !manager.HasComponent<StorageTransfer>(carrier))
                    continue;
                var transfer = manager.GetComponentData<StorageTransfer>(carrier);
                if (transfer.m_Resource != target.m_Resource || transfer.m_Amount != target.m_Value)
                    continue;

                // StorageTransferSystem publishes Pending via EndFrameBarrier.
                // Its verified native action may reach setup before playback.
                // An existing non-pending path, however, has a foreign result.
                if (manager.HasComponent<PathInformation>(carrier) &&
                    (manager.GetComponentData<PathInformation>(carrier).m_State & PathFlags.Pending) == 0)
                    continue;
                if (!ClosedActions.TryAdd(carrier, row.m_ActionIndex))
                    ClosedActions[carrier] = -1;
            }
            if (ClosedActions.Count == 0)
                return;

            // Multiple result writers on one carrier stay on the original
            // path. The same action's fixed endpoint has the same index.
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                if (!ClosedActions.TryGetValue(row.m_Owner, out int action) || action < 0)
                    continue;
                if (action != row.m_ActionIndex)
                    ClosedActions[row.m_Owner] = -1;
                else if (row.m_ActionStart)
                {
                    if (!IsStoragePurchase(row) || !TradeEndpoints.Add(row.m_Owner))
                        ClosedActions[row.m_Owner] = -1;
                }
                else if (row.m_Target.m_Type != default || row.m_Target.m_Entity != Entity.Null ||
                    !FixedEndpoints.Add(row.m_Owner))
                    ClosedActions[row.m_Owner] = -1;
            }

            var adapter = new NativeRows(rows);
            int keptEnd = EarlyStoragePartition.MoveClosedToEnd<NativeRows, Item>(ref adapter, first, end,
                IsMarked, OriginalRows, ClosedRows);
            if (keptEnd == end)
                return;
            batchOwner = setup;
            batchRevision = BriarRuntime.PolicyRevision;
            (typedFirst, typedEnd, activeEnd) = (first, end, keptEnd);
            hasPlan = true;
        }
        catch (Exception error)
        {
            ClearBatch();
            Disable($"faulted: {error.GetBaseException().Message}");
        }
        finally
        {
            if (start != 0)
                Counters[5] += Stopwatch.GetTimestamp() - start;
        }
    }

    internal static void Dispatch(PathfindSetupSystem setup, int first, int end)
    {
        if (!hasPlan || batchOwner != setup || first != typedFirst || end != typedEnd)
        {
            findTargets(setup, first, end);
            return;
        }

        if (activeEnd != first)
            findTargets(setup, first, activeEnd);

        if (captureEnabled && !dispatched)
        {
            Counters[2] += end - activeEnd;
            if (activeEnd == first)
                Counters[7]++;
        }
        dispatched = true;
    }

    private static bool Marked(Item row) =>
        IsStoragePurchase(row) && ClosedActions.TryGetValue(row.m_Owner, out int action) &&
        action == row.m_ActionIndex && TradeEndpoints.Contains(row.m_Owner) && FixedEndpoints.Contains(row.m_Owner);

    internal static bool WasStopped(PathfindSetupSystem setup, Item row) =>
        dispatched && setup == batchOwner && batchRevision == BriarRuntime.PolicyRevision &&
        IsStoragePurchase(row) && Marked(row);

    internal static void ObserveClosedCandidates(Item row, Entity property, int preparedCount, bool earlyDispatched)
    {
        if (!captureEnabled || !IsClosed(row, property))
            return;
        Counters[1]++;
        if (preparedCount > 0)
        {
            Counters[3]++;
            Counters[4] += preparedCount;
        }
        if (earlyDispatched)
            Counters[preparedCount == 0 ? 8 : 9]++;

        for (int index = 0; index < row.m_Buffer.Length; index++)
        {
            if (row.m_Buffer[index].m_Target == Entity.Null)
                continue;
            Counters[10]++;
            break;
        }
    }

    private struct NativeRows(NativeList<Item> rows) : IEarlyStorageRows<Item>
    {
        public Item Read(int index) => rows[index];
        public void Write(int index, Item row) => rows[index] = row;
    }
}
