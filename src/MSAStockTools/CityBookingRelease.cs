using System;
using Game.Companies;
using Game.Economy;

namespace MSA.StockTools;

public sealed partial class StockToolUi
{
    private readonly record struct CityBookingRelease(long ReleaseKg, long RetainedKg, string Status, bool CanRemove);

    private static bool IsCityQueueResource(Resource resource) => resource is not
        (Resource.NoResource or Resource.Money or Resource.Last or Resource.Garbage or Resource.UnsortedMail or
        Resource.LocalMail or Resource.OutgoingMail);

    private static CityBookingRelease CalculateCityBookingRelease(CityBookingKey key, CityBookingBalances amounts,
        CityCargoLoad load, CityRoadQueueEvidence queued)
    {
        long receiving = amounts.IncomingKg;
        long waiting = amounts.OutgoingKg;
        if (!IsCityQueueResource(key.Resource) || key.Mode is not (StorageTransferFlags.Car or StorageTransferFlags.Transport))
            return Protected("Resource or freight mode is outside verified booking release.");
        if (amounts.HasNegativeKg)
            return Protected("A native row has an invalid booking amount.");
        if (load.Unresolved)
            return Protected("A loaded vehicle may use this booking. Its freight leg could not be verified.");
        if (queued.Ambiguous)
            return Protected("A pending truck trip could not be matched to the booking and sender stock.");

        long retained = load.LoadedKg;
        if (retained > receiving)
            return Protected("The receiver's reservation does not cover the observed load.");
        if (queued.QueuedKg > 0 && queued.QueuedKg > receiving - waiting - retained)
            return Protected("The receiving balance does not cover the queued trip and loaded weight.");

        long released = Math.Max(waiting, receiving) - retained;
        if (released == 0 && waiting == 0)
            return new CityBookingRelease(0, retained,
                retained > 0 ? "The receiving reservation is needed for loaded goods." : "No booked amount.", false);

        string status = queued.QueuedKg > 0 ? "Truck trip queued but not loaded. Its stock will be restored."
            : retained > 0 ? "The waiting amount can be released."
            : amounts.IncomingCount != 1 || amounts.OutgoingCount != 1
                ? "No load linked. Existing reservation rows can be released."
                : "Waiting. Ready to release.";
        return new CityBookingRelease(released, retained, status, true);

        CityBookingRelease Protected(string reason) => new(0, receiving, reason, false);
    }
}
