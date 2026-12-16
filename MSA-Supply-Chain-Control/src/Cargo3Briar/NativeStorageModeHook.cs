using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Game.Companies;
using Game.Simulation;
using Unity.Burst.Intrinsics;
using Unity.Entities;
using Unity.Jobs;

namespace Cargo3.Briar;

// StorageCompanySystem reconciles rows in Burst jobs. Scheduling just its three
// original jobs through managed IJobChunk dispatch lets the verified predicates
// run, while retaining the game's queries, dependency chain and command buffers.
public static class NativeStorageModeHook
{
    private const BindingFlags Methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly Guid VerifiedEntities = new("448ca7c5-2c89-4230-9733-5ec411e01f75");
    private static readonly Type StorageSystem = typeof(StorageCompanySystem);
    private static readonly Type RegularJob = StorageSystem.GetNestedType("StorageJob", BindingFlags.NonPublic);
    private static readonly Type StationJob = StorageSystem.GetNestedType("StationStorageJob", BindingFlags.NonPublic);
    private static readonly Type OutsideJob = StorageSystem.GetNestedType("OCStationStorageJob", BindingFlags.NonPublic);
    private static readonly MethodInfo Update = StorageSystem.GetMethod("OnUpdate", Methods, null, Type.EmptyTypes, null);
    private static readonly FieldInfo Flags = typeof(StorageTransferRequest).GetField(nameof(StorageTransferRequest.m_Flags));
    private static readonly FieldInfo Amount = typeof(StorageTransferRequest).GetField(nameof(StorageTransferRequest.m_Amount));
    private static readonly MethodInfo Factory = typeof(NativeStorageModeHook).GetMethod(nameof(MakeTranspiler), Methods);
    private static readonly MethodInfo Accept = typeof(NativeStorageModeHook).GetMethod(nameof(AcceptCounterpart), Methods);
    private static readonly List<MethodInfo> Patched = new(3);
    private static MethodInfo process, outsideProcess, unpatch;
    private static Type instructionType;
    private static FieldInfo opcode, operand, labels, blocks;
    private static object harmony;
    private static JobHandle lastScheduled;
    private static bool hasScheduled, ready;
    private static int rewritten;
    private static SimulationSystem dispatchClock;
    private static StorageCompanySystem reconciler;
    private static uint lastReconciliationFrame;
    private static bool hasReconciliationFrame;
    [ThreadStatic] private static bool matchMode;

    internal static bool Ready => ready;

    internal static void BindDispatchClock(SimulationSystem simulation, StorageCompanySystem storage)
    {
        dispatchClock = null;
        reconciler = null;
        hasReconciliationFrame = false;
        if (storage?.GetUpdateInterval(Game.SystemUpdatePhase.GameSimulation) !=
            PartialRoadDispatchRules.StorageReconciliationInterval)
            return;
        dispatchClock = simulation;
        reconciler = storage;
    }

    internal static bool CanStartPartialRoadDispatch() =>
        hasReconciliationFrame && reconciler is { Enabled: true } &&
        PartialRoadDispatchRules.HasReceiptPlaybackWindow(dispatchClock.frameIndex, lastReconciliationFrame);

    internal static void Install()
    {
        if (ready)
        {
            DiagnosticStages.Mark("STORAGE_MODE_HOOK_READY");
            return;
        }
        try
        {
            if (!GameCompatibility.Verified || typeof(Entity).Module.ModuleVersionId != VerifiedEntities ||
                Update == null || Flags == null || Amount == null)
                throw new InvalidOperationException("Unverified game or storage job layout.");
            process = StorageSystem.GetMethod("ProcessStorage", Methods);
            outsideProcess = OutsideJob?.GetMethod("OCProcessStorage", Methods);
            if (process?.GetParameters().Length != 26 || outsideProcess?.GetParameters().Length != 17 ||
                process.ReturnType != typeof(bool) || outsideProcess.ReturnType != typeof(bool))
                throw new InvalidOperationException("Unverified storage reconciliation signatures.");

            var targets = new[] { process, outsideProcess, Update };
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "0Harmony");
            if (assembly == null)
                throw new InvalidOperationException("Harmony is not loaded.");
            var harmonyType = assembly.GetType("HarmonyLib.Harmony", throwOnError: true);
            var patchType = assembly.GetType("HarmonyLib.HarmonyMethod", throwOnError: true);
            var patchInfo = harmonyType.GetMethod("GetPatchInfo", new[] { typeof(MethodBase) });
            if (patchInfo == null || targets.Any(target => patchInfo.Invoke(null, new object[] { target }) != null))
                throw new InvalidOperationException("Storage reconciliation is already patched or cannot be inspected.");
            var patch = harmonyType.GetMethods().Single(m => m.Name == "Patch" &&
                m.GetParameters().Any(p => p.Name == "transpiler" && p.ParameterType == patchType));
            unpatch = harmonyType.GetMethod("Unpatch", new[] { typeof(MethodBase), typeof(MethodInfo) }) ??
                throw new MissingMethodException("Harmony.Unpatch");
            BindInstructions(assembly.GetType("HarmonyLib.CodeInstruction", throwOnError: true));

            // Initialize the exact closed job types before any change to the game scheduler.
            var initialize = typeof(NativeStorageModeHook).GetMethod(nameof(InitializeJob), Methods);
            foreach (var job in new[] { RegularJob, StationJob, OutsideJob })
                initialize.MakeGenericMethod(job).Invoke(null, null);

            harmony = Activator.CreateInstance(harmonyType, "MSA.Cargo3.StorageMode");
            rewritten = 0;
            int index = Array.FindIndex(patch.GetParameters(), p => p.Name == "transpiler");
            foreach (var target in targets)
            {
                var arguments = new object[patch.GetParameters().Length];
                arguments[0] = target;
                arguments[index] = Activator.CreateInstance(patchType, Factory);
                Patched.Add(target);
                patch.Invoke(harmony, arguments);
            }
            if (rewritten != 7)
                throw new InvalidOperationException("The storage reconciliation or scheduling pattern did not match.");
            ready = true;
            DiagnosticStages.Mark("STORAGE_MODE_HOOK_READY");
        }
        catch (Exception error)
        {
            Detach();
            var reason = error.GetBaseException().Message;
            DiagnosticStages.Mark("STORAGE_MODE_HOOK_UNAVAILABLE", reason);
            Mod.Log.Warn($"Cargo 3 transport-mode reconciliation unavailable: {reason}");
        }
    }

    internal static void Detach()
    {
        ready = false;
        BindDispatchClock(null, null);
        FinishWork();
        if (harmony == null)
            return;
        for (int i = Patched.Count - 1; i >= 0; i--)
        {
            try { unpatch.Invoke(harmony, new object[] { Patched[i], Factory }); }
            catch (Exception error) { Mod.Log.Warn($"Cargo 3 could not detach transport-mode reconciliation: {error.Message}"); }
        }
        Patched.Clear();
        harmony = null;
    }

    internal static void FinishWork()
    {
        if (hasScheduled)
        {
            try { lastScheduled.Complete(); }
            catch (Exception error) { Mod.Log.Warn($"Cargo 3 could not complete its storage reconciliation job: {error.Message}"); }
            finally { hasScheduled = false; }
        }
    }

    private static void BindInstructions(Type type)
    {
        instructionType = type;
        opcode = type.GetField("opcode") ?? throw new MissingFieldException(type.FullName, "opcode");
        operand = type.GetField("operand") ?? throw new MissingFieldException(type.FullName, "operand");
        labels = type.GetField("labels") ?? throw new MissingFieldException(type.FullName, "labels");
        blocks = type.GetField("blocks") ?? throw new MissingFieldException(type.FullName, "blocks");
    }

    public static MethodInfo MakeTranspiler(MethodBase original)
    {
        int target = original == Update ? 0 : original == process ? 1 : original == outsideProcess ? 2 :
            throw new InvalidOperationException("Unexpected storage method.");
        var sequence = typeof(IEnumerable<>).MakeGenericType(instructionType);
        var method = new DynamicMethod("Cargo3StorageModeTranspiler", sequence, new[] { sequence },
            typeof(NativeStorageModeHook), skipVisibility: true);
        method.DefineParameter(1, ParameterAttributes.None, "instructions");
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, target);
        il.Emit(OpCodes.Call, typeof(NativeStorageModeHook).GetMethod(nameof(Rewrite), Methods));
        il.Emit(OpCodes.Castclass, sequence);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private static IEnumerable Rewrite(IEnumerable instructions, int target)
    {
        var code = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(instructionType));
        foreach (object line in instructions)
            code.Add(line);
        if (target == 0 ? RewriteSchedules(code) : RewriteReconciliation(code, target == 1 ? 28 : 19))
            rewritten |= 1 << target;
        else
        {
            rewritten &= ~(1 << target);
            ready = false;
        }
        return code;
    }

    private static bool RewriteSchedules(IList code)
    {
        var jobs = new HashSet<Type> { RegularJob, StationJob, OutsideJob };
        var calls = new List<(object Line, Type Job)>(3);
        foreach (object line in code)
        {
            if (Op(line) != OpCodes.Call || Data(line) is not MethodInfo method || !method.IsGenericMethod ||
                method.DeclaringType != typeof(JobChunkExtensions) || method.Name != nameof(JobChunkExtensions.Schedule) ||
                method.GetGenericArguments() is not { Length: 1 } job || !jobs.Contains(job[0]))
                continue;
            var p = method.GetParameters();
            if (method.ReturnType != typeof(JobHandle) || p.Length != 3 || p[0].ParameterType != job[0] ||
                p[1].ParameterType != typeof(EntityQuery) || p[2].ParameterType != typeof(JobHandle))
                return false;
            calls.Add((line, job[0]));
        }
        if (calls.Count != jobs.Count || calls.Select(call => call.Job).Distinct().Count() != jobs.Count)
            return false;
        var schedule = typeof(NativeStorageModeHook).GetMethod(nameof(Schedule), Methods);
        foreach (var (line, job) in calls)
            operand.SetValue(line, schedule.MakeGenericMethod(job));
        return true;
    }

    private static bool RewriteReconciliation(IList code, int outgoingMatchLocal)
    {
        // Both verified methods store the current request in local 8 and use
        // local 14 for the outgoing partner of an incoming request.
        object current = null;
        var matches = new List<int>(2);
        for (int i = 0; i + 7 < code.Count; i++)
        {
            if (Op(code[i]) != OpCodes.Ldloc_S || Data(code[i]) is not LocalVariableInfo local ||
                local.LocalType != typeof(StorageTransferRequest) || Op(code[i + 1]) != OpCodes.Ldfld ||
                !Equals(Data(code[i + 1]), Flags) || Op(code[i + 2]) != OpCodes.Ldc_I4_8 || Op(code[i + 3]) != OpCodes.And)
                continue;
            if (local.LocalIndex == 8)
                current = local;
            var branch = Op(code[i + 4]);
            bool incoming = local.LocalIndex == 14 && (branch == OpCodes.Brtrue_S || branch == OpCodes.Brtrue);
            bool outgoing = local.LocalIndex == outgoingMatchLocal && (branch == OpCodes.Brfalse_S || branch == OpCodes.Brfalse);
            int amountLoad = i + (incoming ? 6 : 5);
            if ((incoming || outgoing) && Op(code[amountLoad]) == OpCodes.Ldloc_S &&
                Equals(Data(code[amountLoad]), local) && Op(code[amountLoad + 1]) == OpCodes.Ldfld &&
                Equals(Data(code[amountLoad + 1]), Amount))
                matches.Add(i);
        }
        if (current == null || matches.Count != 2 ||
            ((LocalVariableInfo)Data(code[matches[0]])).LocalIndex != 14 ||
            ((LocalVariableInfo)Data(code[matches[1]])).LocalIndex != outgoingMatchLocal ||
            matches.Any(i => !BoundaryIsEmpty(code[i + 2]) || !BoundaryIsEmpty(code[i + 3]) || !BoundaryIsEmpty(code[i + 4])))
            return false;
        matches.Reverse();
        foreach (int i in matches)
        {
            Set(code[i + 2], OpCodes.Ldloc_S, current);
            Set(code[i + 3], OpCodes.Ldfld, Flags);
            opcode.SetValue(code[i + 4], OpCodes.Brfalse);
            code.Insert(i + 4, Activator.CreateInstance(instructionType, OpCodes.Call, Accept));
        }
        return true;
    }

    private static OpCode Op(object line) => (OpCode)opcode.GetValue(line);
    private static object Data(object line) => operand.GetValue(line);
    private static bool BoundaryIsEmpty(object line) =>
        ((IList)labels.GetValue(line)).Count == 0 && ((IList)blocks.GetValue(line)).Count == 0;
    private static void Set(object line, OpCode op, object value)
    {
        opcode.SetValue(line, op);
        operand.SetValue(line, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MatchingCounterpart(StorageTransferFlags current, StorageTransferFlags counterpart) =>
        counterpart == (current ^ StorageTransferFlags.Incoming);

    private static bool AcceptCounterpart(StorageTransferFlags counterpart, StorageTransferFlags current) =>
        matchMode ? MatchingCounterpart(current, counterpart) :
            ((counterpart ^ current) & StorageTransferFlags.Incoming) != 0;

    private static void InitializeJob<T>() where T : struct, IJobChunk =>
        JobChunkExtensions.EarlyJobInit<ManagedStorageJob<T>>();

    public static JobHandle Schedule<T>(T native, EntityQuery query, JobHandle dependencies) where T : struct, IJobChunk
    {
        if (dispatchClock != null && typeof(T) == RegularJob)
        {
            lastReconciliationFrame = dispatchClock.frameIndex;
            hasReconciliationFrame = true;
        }
        if (!ready || !BriarRuntime.IsReady || !BriarRuntime.HasTradeWork)
            return native.Schedule(query, dependencies);
        lastScheduled = new ManagedStorageJob<T> { Native = native }.Schedule(query, dependencies);
        hasScheduled = true;
        return lastScheduled;
    }

    private struct ManagedStorageJob<T> : IJobChunk where T : struct, IJobChunk
    {
        public T Native;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            bool previous = matchMode;
            matchMode = true;
            try { Native.Execute(in chunk, unfilteredChunkIndex, useEnabledMask, in chunkEnabledMask); }
            finally { matchMode = previous; }
        }
    }
}
