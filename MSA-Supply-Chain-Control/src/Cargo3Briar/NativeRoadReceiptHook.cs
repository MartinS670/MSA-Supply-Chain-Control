using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Game.Companies;
using Game.Economy;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace Cargo3.Briar;

// Road arrivals must debit their own reservation even if a train booking for
// the same endpoints and goods was added while the truck was in transit.
public static class NativeRoadReceiptHook
{
    private const BindingFlags Methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static readonly Guid VerifiedEntities = new("448ca7c5-2c89-4230-9733-5ec411e01f75");
    private static readonly Guid VerifiedCollections = new("3d53097a-6322-4d8f-acf3-df3270f29e6e");
    private static readonly Type Deliver = typeof(DeliveryTruckAISystem).GetNestedType("DeliverJob", Methods);
    private static readonly MethodInfo Execute = Deliver?.GetMethod("Execute", Methods, null, Type.EmptyTypes, null);
    private static readonly MethodInfo Update = typeof(DeliveryTruckAISystem).GetNestedType("Actions", Methods)?
        .GetMethod("OnUpdate", Methods, null, Type.EmptyTypes, null);
    private static readonly FieldInfo Flags = typeof(StorageTransferRequest).GetField(nameof(StorageTransferRequest.m_Flags));
    private static readonly FieldInfo Target = typeof(StorageTransferRequest).GetField(nameof(StorageTransferRequest.m_Target));
    private static readonly FieldInfo Goods = typeof(StorageTransferRequest).GetField(nameof(StorageTransferRequest.m_Resource));
    private static readonly FieldInfo Amount = typeof(StorageTransferRequest).GetField(nameof(StorageTransferRequest.m_Amount));
    private static readonly FieldInfo ReceiptTarget = typeof(DeliveryTruckAISystem).GetNestedType("DeliveredStack", Methods)?
        .GetField("target", Methods);
    private static readonly MethodInfo Factory = typeof(NativeRoadReceiptHook).GetMethod(nameof(MakeTranspiler), Methods);
    private static object harmony;
    private static MethodInfo unpatch;
    private static Type instructionType;
    private static FieldInfo opcode, operand, labels, blocks;
    private static int rewritten;
    private static NativeParallelHashMap<Entity, Resource> scope;
    private static JobHandle lastScheduled;
    private static bool hasScheduled;
    internal static bool Ready { get; private set; }
    [ThreadStatic] private static NativeParallelHashMap<Entity, Resource>.ReadOnly receiptScope;

    internal static void Install()
    {
        if (Ready)
        {
            DiagnosticStages.Mark("ROAD_RECEIPT_HOOK_READY");
            return;
        }
        try
        {
            if (!GameCompatibility.Verified || typeof(Entity).Module.ModuleVersionId != VerifiedEntities ||
                typeof(NativeParallelHashMap<Entity, Resource>).Module.ModuleVersionId != VerifiedCollections ||
                Deliver == null || !typeof(IJob).IsAssignableFrom(Deliver) || Execute == null || Update == null ||
                Flags == null || Target == null || Goods == null || Amount == null || ReceiptTarget?.FieldType != typeof(Entity))
                throw new InvalidOperationException("Unverified game or road delivery job layout.");

            Assembly harmonyAssembly = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (assembly.GetName().Name == "0Harmony")
                {
                    harmonyAssembly = assembly;
                    break;
                }
            if (harmonyAssembly == null)
                throw new InvalidOperationException("Harmony is not loaded.");
            var harmonyType = harmonyAssembly.GetType("HarmonyLib.Harmony", throwOnError: true);
            var patchType = harmonyAssembly.GetType("HarmonyLib.HarmonyMethod", throwOnError: true);
            var patchInfo = harmonyType.GetMethod("GetPatchInfo", new[] { typeof(MethodBase) });
            if (patchInfo == null || patchInfo.Invoke(null, new object[] { Execute }) != null ||
                patchInfo.Invoke(null, new object[] { Update }) != null)
                throw new InvalidOperationException("Road receipts are already patched or cannot be inspected.");

            MethodInfo patch = null;
            int transpiler = -1;
            foreach (var method in harmonyType.GetMethods())
            {
                if (method.Name != "Patch")
                    continue;
                var parameters = method.GetParameters();
                if (parameters.Length == 0 || parameters[0].ParameterType != typeof(MethodBase))
                    continue;
                transpiler = Array.FindIndex(parameters, parameter => parameter.Name == "transpiler" &&
                    parameter.ParameterType == patchType);
                if (transpiler >= 1)
                {
                    patch = method;
                    break;
                }
            }
            if (patch == null)
                throw new MissingMethodException("Harmony.Patch with transpiler");
            unpatch = harmonyType.GetMethod("Unpatch", new[] { typeof(MethodBase), typeof(MethodInfo) }) ??
                throw new MissingMethodException("Harmony.Unpatch");
            instructionType = harmonyAssembly.GetType("HarmonyLib.CodeInstruction", throwOnError: true);
            opcode = instructionType.GetField("opcode") ?? throw new MissingFieldException("CodeInstruction.opcode");
            operand = instructionType.GetField("operand") ?? throw new MissingFieldException("CodeInstruction.operand");
            labels = instructionType.GetField("labels") ?? throw new MissingFieldException("CodeInstruction.labels");
            blocks = instructionType.GetField("blocks") ?? throw new MissingFieldException("CodeInstruction.blocks");

            typeof(NativeRoadReceiptHook).GetMethod(nameof(InitializeJob), Methods).MakeGenericMethod(Deliver).Invoke(null, null);
            harmony = Activator.CreateInstance(harmonyType, "MSA.Cargo3.RoadReceipt");
            rewritten = 0;
            var arguments = new object[patch.GetParameters().Length];
            arguments[transpiler] = Activator.CreateInstance(patchType, Factory);
            foreach (var target in new[] { Execute, Update })
            {
                arguments[0] = target;
                patch.Invoke(harmony, arguments);
            }
            if (rewritten != 3)
            {
                string predicate = (rewritten & 1) != 0 ? "verified" : "not a unique receipt and branch destination";
                string schedule = (rewritten & 2) != 0 ? "verified" : "not a unique native delivery schedule";
                throw new InvalidOperationException($"Harmony {harmonyAssembly.GetName().Version}: DeliverJob.Execute {predicate}; " +
                    $"DeliveryTruckAISystem.Actions.OnUpdate {schedule}.");
            }
            Ready = true;
            DiagnosticStages.Mark("ROAD_RECEIPT_HOOK_READY");
        }
        catch (Exception error)
        {
            Detach();
            string reason = error.GetBaseException().Message;
            DiagnosticStages.Mark("ROAD_RECEIPT_HOOK_UNAVAILABLE", reason);
            Mod.Log.Warn($"Cargo 3 partial road dispatch unavailable: {reason}");
        }
    }

    internal static void Track(Entity actor, Resource goods)
    {
        if (goods == Resource.NoResource || actor == Entity.Null)
            return;
        if (!scope.IsCreated)
            scope = new NativeParallelHashMap<Entity, Resource>(16, Allocator.Persistent);
        // Native safety does not allow even a read via the writer view while
        // jobs are outstanding. Reading the readonly view is safe with other readers.
        var current = scope.AsReadOnly().TryGetValue(actor, out var existing) ? existing : Resource.NoResource;
        if ((current & goods) == goods)
            return;
        FinishWork();
        if (scope.Count() == scope.Capacity && !scope.ContainsKey(actor))
            scope.Capacity *= 2;
        scope[actor] = current | goods;
    }

    private static void FinishWork()
    {
        if (!hasScheduled)
            return;
        try { lastScheduled.Complete(); }
        finally { hasScheduled = false; }
    }

    internal static void ResetCity()
    {
        FinishWork();
        if (scope.IsCreated)
            scope.Dispose();
        scope = default;
    }

    internal static void Detach()
    {
        Ready = false;
        ResetCity();
        if (harmony == null)
            return;
        foreach (var target in new[] { Update, Execute })
            try { unpatch.Invoke(harmony, new object[] { target, Factory }); }
            catch (Exception error) { Mod.Log.Warn($"Cargo 3 could not detach the road receipt hook: {error.Message}"); }
        harmony = null;
    }

    public static MethodInfo MakeTranspiler(MethodBase original)
    {
        int target = original == Execute ? 1 : original == Update ? 2 :
            throw new InvalidOperationException("Unexpected road receipt method.");
        var type = typeof(IEnumerable<>).MakeGenericType(instructionType);
        var method = new DynamicMethod("Cargo3RoadReceiptTranspiler", type, new[] { type },
            typeof(NativeRoadReceiptHook), skipVisibility: true);
        method.DefineParameter(1, ParameterAttributes.None, "instructions");
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, target);
        il.Emit(OpCodes.Call, typeof(NativeRoadReceiptHook).GetMethod(nameof(Rewrite), Methods));
        il.Emit(OpCodes.Castclass, type);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private static IEnumerable Rewrite(IEnumerable instructions, int target)
    {
        var code = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(instructionType));
        foreach (var instruction in instructions)
            code.Add(instruction);
        if (target == 1 ? RewritePredicate(code) : RewriteSchedule(code))
            rewritten |= target;
        else
        {
            rewritten &= ~target;
            Ready = false;
        }
        return code;
    }

    private static bool RewritePredicate(IList code)
    {
        int match = -1;
        Label skip = default;
        for (int i = 0; i + 16 < code.Count; i++)
        {
            if (Op(code[i]) != OpCodes.Ldloc_S || operand.GetValue(code[i]) is not LocalVariableInfo local ||
                local.LocalType != typeof(StorageTransferRequest) || Op(code[i + 1]) != OpCodes.Ldfld ||
                !Equals(operand.GetValue(code[i + 1]), Flags) || Op(code[i + 2]) != OpCodes.Ldc_I4_8 ||
                Op(code[i + 3]) != OpCodes.And || (Op(code[i + 4]) != OpCodes.Brfalse_S && Op(code[i + 4]) != OpCodes.Brfalse) ||
                Op(code[i + 5]) != OpCodes.Ldloc_S || !Equals(operand.GetValue(code[i + 5]), local) ||
                Op(code[i + 6]) != OpCodes.Ldfld || !Equals(operand.GetValue(code[i + 6]), Target) ||
                (Op(code[i + 9]) != OpCodes.Brfalse_S && Op(code[i + 9]) != OpCodes.Brfalse) ||
                Op(code[i + 10]) != OpCodes.Ldloc_S || !Equals(operand.GetValue(code[i + 10]), local) ||
                Op(code[i + 11]) != OpCodes.Ldfld || !Equals(operand.GetValue(code[i + 11]), Goods) ||
                Op(code[i + 12]) != OpCodes.Ldloc_0 || Op(code[i + 13]) != OpCodes.Ldfld ||
                operand.GetValue(code[i + 13]) is not FieldInfo resource || resource.DeclaringType != ReceiptTarget.DeclaringType ||
                resource.Name != "resource" || resource.FieldType != typeof(Resource) ||
                (Op(code[i + 14]) != OpCodes.Bne_Un_S && Op(code[i + 14]) != OpCodes.Bne_Un) ||
                Op(code[i + 15]) != OpCodes.Ldloc_S || !Equals(operand.GetValue(code[i + 15]), local) ||
                Op(code[i + 16]) != OpCodes.Ldfld || !Equals(operand.GetValue(code[i + 16]), Amount))
                continue;
            if (match >= 0 || !Unlabelled(code[i + 15]) || !TryResolveSharedSkip(code, i, out skip))
                return false;
            match = i;
        }
        if (match < 0)
            return false;
        var row = operand.GetValue(code[match]);
        opcode.SetValue(code[match + 4], OpCodes.Brfalse);
        opcode.SetValue(code[match + 9], OpCodes.Brfalse);
        opcode.SetValue(code[match + 14], OpCodes.Bne_Un);
        int insertion = match + 15;
        code.Insert(insertion++, Activator.CreateInstance(instructionType, OpCodes.Ldloc_S, row));
        code.Insert(insertion++, Activator.CreateInstance(instructionType, OpCodes.Ldloc_0, null));
        code.Insert(insertion++, Activator.CreateInstance(instructionType, OpCodes.Ldfld, ReceiptTarget));
        code.Insert(insertion++, Activator.CreateInstance(instructionType, OpCodes.Call,
            typeof(NativeRoadReceiptHook).GetMethod(nameof(MatchesReceipt), Methods)));
        code.Insert(insertion, Activator.CreateInstance(instructionType, OpCodes.Brfalse, skip));
        return true;
    }

    private static bool TryResolveSharedSkip(IList code, int predicate, out Label skip)
    {
        skip = default;
        if (operand.GetValue(code[predicate + 4]) is not Label incoming ||
            operand.GetValue(code[predicate + 9]) is not Label source ||
            operand.GetValue(code[predicate + 14]) is not Label goods)
            return false;

        // Harmony can give each jump its own Label, even when the target
        // instruction is the same. Check the owning instruction of every
        // referenced label before inserting any code.
        int destination = -1, incomingMatches = 0, sourceMatches = 0, goodsMatches = 0;
        for (int i = 0; i < code.Count; i++)
        {
            foreach (object value in (IList)labels.GetValue(code[i]))
            {
                if (value is not Label label)
                    return false;
                bool matchesIncoming = label.Equals(incoming);
                bool matchesSource = label.Equals(source);
                bool matchesGoods = label.Equals(goods);
                if (!matchesIncoming && !matchesSource && !matchesGoods)
                    continue;
                if (destination >= 0 && destination != i)
                    return false;
                destination = i;
                if (matchesIncoming) incomingMatches++;
                if (matchesSource) sourceMatches++;
                if (matchesGoods) goodsMatches++;
            }
        }
        if (destination <= predicate + 16 || incomingMatches != 1 || sourceMatches != 1 || goodsMatches != 1)
            return false;
        skip = goods;
        return true;
    }

    private static bool RewriteSchedule(IList code)
    {
        object call = null;
        foreach (object line in code)
        {
            if (Op(line) != OpCodes.Call || operand.GetValue(line) is not MethodInfo method || !method.IsGenericMethod ||
                method.DeclaringType != typeof(IJobExtensions) || method.Name != nameof(IJobExtensions.Schedule) ||
                method.GetGenericArguments() is not { Length: 1 } job || job[0] != Deliver)
                continue;
            var p = method.GetParameters();
            if (call != null || method.ReturnType != typeof(JobHandle) || p.Length != 2 ||
                p[0].ParameterType != Deliver || p[1].ParameterType != typeof(JobHandle))
                return false;
            call = line;
        }
        if (call == null)
            return false;
        operand.SetValue(call, typeof(NativeRoadReceiptHook).GetMethod(nameof(Schedule), Methods).MakeGenericMethod(Deliver));
        return true;
    }

    private static OpCode Op(object instruction) => (OpCode)opcode.GetValue(instruction);
    private static bool Unlabelled(object instruction) =>
        ((IList)labels.GetValue(instruction)).Count == 0 && ((IList)blocks.GetValue(instruction)).Count == 0;

    internal static bool MatchesRoadReceipt(StorageTransferFlags flags) =>
        flags == (StorageTransferFlags.Car | StorageTransferFlags.Incoming);

    private static bool MatchesReceipt(StorageTransferRequest row, Entity destination) => MatchesRoadReceipt(row.m_Flags) ||
        !receiptScope.IsCreated || (!InScope(row.m_Target, row.m_Resource) && !InScope(destination, row.m_Resource));

    private static bool InScope(Entity actor, Resource resource) => receiptScope.TryGetValue(actor, out var goods) &&
        (goods & resource) != 0;

    private static void InitializeJob<T>() where T : struct, IJob => IJobExtensions.EarlyJobInit<ManagedReceiptJob<T>>();

    public static JobHandle Schedule<T>(T native, JobHandle dependencies) where T : struct, IJob
    {
        if (!Ready || !scope.IsCreated)
            return native.Schedule(dependencies);
        lastScheduled = new ManagedReceiptJob<T> { Native = native, Scope = scope }.Schedule(dependencies);
        hasScheduled = true;
        return lastScheduled;
    }

    private struct ManagedReceiptJob<T> : IJob where T : struct, IJob
    {
        public T Native;
        [ReadOnly] public NativeParallelHashMap<Entity, Resource> Scope;

        public void Execute()
        {
            var previous = receiptScope;
            receiptScope = Scope.AsReadOnly();
            try { Native.Execute(); }
            finally { receiptScope = previous; }
        }
    }
}
