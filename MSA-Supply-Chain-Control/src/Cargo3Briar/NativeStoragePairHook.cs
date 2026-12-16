using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Game.Economy;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace Cargo3.Briar;

// The game compiles the consumer through Burst. Observe its real event queue at
// the managed scheduling call instead of detouring a helper that Burst can inline.
public static class NativeStoragePairHook
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags HiddenStatic = BindingFlags.Static | BindingFlags.NonPublic;
    private const string Owner = "MSA.Cargo3.StoragePairHook";
    private static readonly Guid VerifiedCollections = new("3d53097a-6322-4d8f-acf3-df3270f29e6e");
    private static readonly Guid VerifiedEntities = new("448ca7c5-2c89-4230-9733-5ec411e01f75");
    private static readonly Type JobType = typeof(StorageTransferSystem).GetNestedType("HandleTransfersJob", BindingFlags.NonPublic);
    private static readonly Type EventType = typeof(StorageTransferSystem).GetNestedType("StorageTransferEvent", BindingFlags.NonPublic);
    private static readonly MethodInfo OnUpdate = typeof(StorageTransferSystem).GetMethod("OnUpdate", Hidden,
        null, Type.EmptyTypes, null);
    private static MethodInfo unpatch, transpiler;
    private static object harmony;
    private static Type instructionType;
    private static FieldInfo queueField;
    private static QueueReader reader;
    private static bool applied;

    private delegate void QueueReader(object queue, StoragePairedCheckout checkout);
    [ThreadStatic] private static StoragePairedCheckout armed;
    internal static bool Ready { get; private set; }

    internal static void Install()
    {
        if (Ready || !GameCompatibility.Verified || JobType == null || EventType == null || OnUpdate == null)
            return;
        if (typeof(NativeQueue<int>).Module.ModuleVersionId != VerifiedCollections ||
            typeof(Entity).Module.ModuleVersionId != VerifiedEntities)
        {
            DiagnosticStages.Mark("STORAGE_PAIR_HOOK_UNAVAILABLE", "Unverified Unity queue or buffer assembly.");
            return;
        }
        Type type = null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != "0Harmony")
                continue;
            type = assembly.GetType("HarmonyLib.Harmony", throwOnError: false);
            if (type != null)
                break;
        }
        if (type == null)
            return;

        try
        {
            queueField = JobType.GetField("m_TransferQueue");
            if (queueField?.FieldType != typeof(NativeQueue<>).MakeGenericType(EventType) ||
                EventType.GetField("m_Source")?.FieldType != typeof(Entity) ||
                EventType.GetField("m_Destination")?.FieldType != typeof(Entity) ||
                EventType.GetField("m_Resource")?.FieldType != typeof(Resource) ||
                EventType.GetField("m_Amount")?.FieldType != typeof(int))
                return;

            var getPatchInfo = type.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static,
                null, new[] { typeof(MethodBase) }, null) ?? throw new MissingMethodException("Harmony.GetPatchInfo");
            object info = getPatchInfo.Invoke(null, new object[] { OnUpdate });
            if (info != null)
            {
                var previous = info.GetType().GetField("Transpilers")?.GetValue(info) as IEnumerable ??
                    info.GetType().GetProperty("Transpilers")?.GetValue(info) as IEnumerable;
                if (previous == null)
                    return;
                foreach (object patch in previous)
                    if (patch?.GetType().GetField("owner")?.GetValue(patch) as string != Owner)
                    {
                        DiagnosticStages.Mark("STORAGE_PAIR_HOOK_UNAVAILABLE", "Another mod rewrites the storage consumer.");
                        return;
                    }
            }

            instructionType = type.Assembly.GetType("HarmonyLib.CodeInstruction", throwOnError: true);
            Type harmonyMethod = type.Assembly.GetType("HarmonyLib.HarmonyMethod", throwOnError: true);
            MethodInfo patchMethod = null;
            int transpilerIndex = -1;
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                var parameters = method.GetParameters();
                if (method.Name != "Patch" || parameters.Length == 0 || parameters[0].ParameterType != typeof(MethodBase))
                    continue;
                int index = Array.FindIndex(parameters, parameter => parameter.Name == "transpiler" &&
                    parameter.ParameterType == harmonyMethod);
                if (index < 1)
                    continue;
                patchMethod = method;
                transpilerIndex = index;
                break;
            }
            if (patchMethod == null)
                throw new MissingMethodException("Harmony.Patch with transpiler");
            unpatch = type.GetMethod("Unpatch", BindingFlags.Instance | BindingFlags.Public, null,
                new[] { typeof(MethodBase), typeof(MethodInfo) }, null) ?? throw new MissingMethodException("Harmony.Unpatch");
            transpiler = typeof(NativeStoragePairHook).GetMethod(nameof(MakeTranspiler));
            reader = (QueueReader)typeof(NativeStoragePairHook).GetMethod(nameof(ReadQueue), HiddenStatic)
                .MakeGenericMethod(EventType).CreateDelegate(typeof(QueueReader));
            harmony = Activator.CreateInstance(type, Owner);
            var arguments = new object[patchMethod.GetParameters().Length];
            arguments[0] = OnUpdate;
            arguments[transpilerIndex] = Activator.CreateInstance(harmonyMethod, transpiler);
            applied = false;
            patchMethod.Invoke(harmony, arguments);
            if (!applied)
                throw new InvalidOperationException("The native storage scheduling call did not match exactly once.");
            Ready = true;
            DiagnosticStages.Mark("STORAGE_PAIR_HOOK_READY");
        }
        catch (Exception error)
        {
            Detach();
            DiagnosticStages.Mark("STORAGE_PAIR_HOOK_UNAVAILABLE", error.GetBaseException().Message);
            Mod.Log.Warn($"Cargo 3 paired storage checkout unavailable: {error.GetBaseException().Message}");
        }
    }

    internal static void Arm(StoragePairedCheckout checkout) => armed = checkout;

    internal static void Release(StoragePairedCheckout checkout)
    {
        if (ReferenceEquals(armed, checkout))
            armed = null;
    }

    internal static void Detach()
    {
        armed = null;
        Ready = false;
        if (harmony == null)
            return;
        try { unpatch.Invoke(harmony, new object[] { OnUpdate, transpiler }); }
        catch (Exception error) { Mod.Log.Warn($"Cargo 3 could not detach the storage checkout observer: {error.Message}"); }
        finally { harmony = null; }
    }

    public static MethodInfo MakeTranspiler(MethodBase original)
    {
        Type sequence = typeof(IEnumerable<>).MakeGenericType(instructionType);
        var method = new DynamicMethod("Cargo3StoragePairTranspiler", sequence, new[] { sequence },
            typeof(NativeStoragePairHook), skipVisibility: true);
        method.DefineParameter(1, ParameterAttributes.None, "instructions");
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, typeof(NativeStoragePairHook).GetMethod(nameof(Rewrite), HiddenStatic));
        il.Emit(OpCodes.Castclass, sequence);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private static IEnumerable Rewrite(IEnumerable instructions)
    {
        var code = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(instructionType));
        var opcode = instructionType.GetField("opcode");
        var operand = instructionType.GetField("operand");
        int match = -1, count = 0;
        foreach (object line in instructions)
        {
            if ((OpCode)opcode.GetValue(line) == OpCodes.Call && operand.GetValue(line) is MethodInfo method &&
                method.DeclaringType == typeof(IJobExtensions) && method.Name == nameof(IJobExtensions.Schedule) &&
                method.IsGenericMethod && method.GetGenericArguments() is { Length: 1 } arguments &&
                arguments[0] == JobType && method.ReturnType == typeof(JobHandle) &&
                method.GetParameters() is { Length: 2 } parameters && parameters[0].ParameterType == JobType &&
                parameters[1].ParameterType == typeof(JobHandle))
            {
                count++;
                match = code.Count;
            }
            code.Add(line);
        }
        applied = count == 1;
        if (!applied)
        {
            Ready = false;
            return code;
        }
        // The extra receiver argument belongs to any labels on the scheduling
        // call. Keep their branch destinations when inserting the load.
        var labels = instructionType.GetField("labels");
        var blocks = instructionType.GetField("blocks");
        var nativeCall = code[match];
        var loadReceiver = Activator.CreateInstance(instructionType, OpCodes.Ldarg_0, null);
        labels.SetValue(loadReceiver, labels.GetValue(nativeCall));
        labels.SetValue(nativeCall, Activator.CreateInstance(labels.FieldType));
        if (((IList)blocks.GetValue(nativeCall)).Count != 0)
        {
            applied = Ready = false;
            labels.SetValue(nativeCall, labels.GetValue(loadReceiver));
            return code;
        }
        operand.SetValue(nativeCall, typeof(NativeStoragePairHook).GetMethod(nameof(Schedule)).MakeGenericMethod(JobType));
        code.Insert(match, loadReceiver);
        return code;
    }

    public static JobHandle Schedule<TJob>(TJob job, JobHandle dependencies, StorageTransferSystem consumer)
        where TJob : struct, IJob
    {
        var checkout = armed;
        if (Ready && checkout?.Consumer == consumer)
        {
            armed = null;
            try
            {
                dependencies.Complete();
                reader(queueField.GetValue(job), checkout);
            }
            catch (Exception error) { checkout.Abort(error); }
        }
        return job.Schedule(dependencies);
    }

    private static void ReadQueue<TEvent>(object queue, StoragePairedCheckout checkout) where TEvent : unmanaged
    {
        var typed = (NativeQueue<TEvent>)queue;
        if (typed.Count > StoragePairedCheckout.MaxEvents)
        {
            checkout.Skipped("native_batch_limit");
            return;
        }

        using var snapshot = typed.ToArray(Allocator.Temp);
        foreach (var value in snapshot)
        {
            object boxed = value;
            checkout.Observe((Entity)EventFields<TEvent>.Source.GetValue(boxed),
                (Entity)EventFields<TEvent>.Destination.GetValue(boxed),
                (Resource)EventFields<TEvent>.Goods.GetValue(boxed), (int)EventFields<TEvent>.Amount.GetValue(boxed));
        }
        checkout.MarkWitnessQueueComplete();
        checkout.Prepare();
    }

    private static class EventFields<TEvent>
    {
        internal static readonly FieldInfo Source = typeof(TEvent).GetField("m_Source");
        internal static readonly FieldInfo Destination = typeof(TEvent).GetField("m_Destination");
        internal static readonly FieldInfo Goods = typeof(TEvent).GetField("m_Resource");
        internal static readonly FieldInfo Amount = typeof(TEvent).GetField("m_Amount");
    }
}
