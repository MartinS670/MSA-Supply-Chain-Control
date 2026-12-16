using System;
using System.Reflection;
using Game.Economy;
using Game.Pathfind;
using Unity.Entities;

namespace Cargo3.Briar;

internal static class ImportPolicyBridge
{
    private delegate bool ImportRule<T>(T selection, Entity actor, Entity counterparty, Resource goods, int amount);

    internal static Func<SetupTargetType, Entity, Entity, Resource, int, bool> Bind(Action<string> warn)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name != "EXPIMPTradeController")
                continue;

            try
            {
                var controller = assembly.GetType("MsaTradeController.ControllerRuntime");
                var selection = assembly.GetType("MsaTradeController.TradeSelection");
                if (controller == null || selection?.IsEnum != true)
                    return null;
                var method = controller.GetMethod("BlocksTrade", BindingFlags.Public | BindingFlags.Static, null,
                    new[] { selection, typeof(Entity), typeof(Entity), typeof(Resource), typeof(int) }, null);
                if (method?.ReturnType != typeof(bool))
                    return null;
                return (Func<SetupTargetType, Entity, Entity, Resource, int, bool>)
                    typeof(ImportPolicyBridge).GetMethod(nameof(BindRule), BindingFlags.NonPublic | BindingFlags.Static)
                        .MakeGenericMethod(selection).Invoke(null, new object[] { method });
            }
            catch (Exception error)
            {
                warn($"Cargo 3 could not attach the optional MSA Import / Export candidate check: {error.Message}");
                return null;
            }
        }
        return null;
    }

    private static Func<SetupTargetType, Entity, Entity, Resource, int, bool> BindRule<T>(MethodInfo method)
        where T : struct, Enum
    {
        var check = (ImportRule<T>)method.CreateDelegate(typeof(ImportRule<T>));
        var seller = Enum.Parse<T>("Seller");
        var export = Enum.Parse<T>("Export");
        var storage = Enum.Parse<T>("Storage");
        return (kind, actor, counterparty, goods, amount) => kind switch
        {
            SetupTargetType.ResourceSeller => check(seller, actor, counterparty, goods, amount),
            SetupTargetType.ResourceExport => check(export, actor, counterparty, goods, amount),
            SetupTargetType.StorageTransfer => check(storage, actor, counterparty, goods, amount),
            _ => false
        };
    }
}
