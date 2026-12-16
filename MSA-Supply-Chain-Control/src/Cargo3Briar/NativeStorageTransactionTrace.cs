using System;
using Game.Economy;
using Unity.Entities;

namespace Cargo3.Briar;

// Diagnostic callbacks attach from the separate Backley meter. The core
// never writes trace files and does not arm a witness when both are unset.
public static class NativeStorageTransactionTrace
{
    public static Func<Entity, Entity, Entity, Resource, bool> Select { get; set; }
    public static Action<uint, uint, Entity, Entity, Entity, Resource, int, string> Observe { get; set; }

    internal static bool IsSelected(Entity carrier, Entity seller, Entity buyer, Resource goods)
    {
        var select = Select;
        if (select == null || Observe == null)
            return false;
        try { return select(carrier, seller, buyer, goods); }
        catch (Exception error)
        {
            if (ReferenceEquals(Select, select))
                Select = null;
            Mod.Log.Warn($"Cargo 3 stopped the storage transaction trace selector: {error.Message}");
            return false;
        }
    }

    internal static void Record(uint frame, uint requestFrame, Entity carrier, Entity seller, Entity buyer,
        Resource goods, int signedKg, string detail)
    {
        var observer = Observe;
        if (observer == null)
            return;
        try { observer(frame, requestFrame, carrier, seller, buyer, goods, signedKg, detail); }
        catch (Exception error)
        {
            if (ReferenceEquals(Observe, observer))
                Observe = null;
            Mod.Log.Warn($"Cargo 3 stopped the storage transaction trace observer: {error.Message}");
        }
    }
}
