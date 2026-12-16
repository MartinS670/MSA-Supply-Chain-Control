using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Colossal.UI.Binding;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Rendering;
using Game.Tools;
using Game.Vehicles;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;

namespace MSA.StockTools;

public sealed partial class StockToolUi
{
    private static readonly Guid CityBookingsGameModule = new("a60b6406-9c42-47a2-b6fe-fc4cb2d36e3d");

    private readonly record struct CityBookingKey(Entity From, Entity To, Resource Resource, StorageTransferFlags Mode);

    private struct CityBookingBalances
    {
        internal int OutgoingCount;
        internal int IncomingCount;
        internal long OutgoingKg;
        internal long IncomingKg;
        internal bool HasNegativeKg;
    }

    private sealed record CityBookingRow(string Id, string From, string To, string Resource, string Mode,
        long AmountKg, long RetainedKg, bool CanRemove, string Status, int OutgoingCount, int IncomingCount,
        long OutgoingKg, long IncomingKg)
    {
        public string? FromId { get; init; }
        public string? ToId { get; init; }
        public long? LoadedKg { get; init; }
        public string? TransportStatus { get; init; }
        public long ReleaseKg { get; init; }
        public long QueuedKg { get; init; }
        public uint? FirstSeenFrame { get; init; }
        public uint? LastObservedChangeFrame { get; init; }
        public uint? BookedFrame { get; init; }
        public string? BookedGameDate { get; init; }
        public string? BookedGameTime { get; init; }
        public int? BookedAgeMinutes { get; init; }
    }

    private sealed record CityBookingEntry(CityBookingKey Key, CityBookingRow Row);

    private sealed record CityBookingSnapshot(int Scene, uint Frame, CityBookingEntry[] Entries,
        Dictionary<Entity, StorageTransferRequest[]> Buffers)
    {
        internal Dictionary<CityBookingKey, CityBookingObservation> Observations { get; init; } = new();
        internal CityRoadQueueSnapshot? RoadQueue { get; init; }
    }

    private sealed record CityBookingObservation(CityBookingRow Row, Entity From, Entity To, long? LoadedKg,
        uint FirstSeenFrame, uint? LastObservedChangeFrame);

    private sealed class CityBookingRequest
    {
        public bool All { get; set; }
        public string[] Resources { get; set; } = Array.Empty<string>();
        public string[] Ids { get; set; } = Array.Empty<string>();
    }

    private sealed record CityBookingReview(bool All, string[] Resources, int RowCount, long ReleaseKg, long RetainedKg,
        int ProtectedCount, long ProtectedKg)
    {
        public string[] Ids { get; init; } = Array.Empty<string>();
    }

    private sealed record CityBookingPending(CityBookingRequest Request, CityBookingSnapshot Snapshot,
        CityBookingEntry[] Selected, CityBookingReview Review);

    private sealed record CityBookingResult(int ReleasedCount, long ReleasedKg, long RetainedKg, int ProtectedCount,
        long ProtectedKg, int? RemainingCount, long? RemainingKg);

    private sealed record CityBookingBufferChange(Entity Actor, StorageTransferRequest[] Before, StorageTransferRequest[] After);

    private readonly record struct CityBookingEdit(long ExpectedKg, int ExpectedRows, long RetainedKg);

    private ValueBinding<string> cityBookingState = null!;
    private EntityQuery cityBookingOwners;
    private EntityQuery cityBookingCargoVehicles;
    private EntityQuery cityBookingTruckVehicles;
    private CityBookingSnapshot? cityBookingSnapshot;
    private CityBookingPending? cityBookingPending;
    private CityBookingResult? cityBookingResult;
    private string cityBookingToken = "";
    private string cityBookingMessage = "";
    private int cityBookingObservationScene = -1;
    private Dictionary<CityBookingKey, CityBookingObservation> cityBookingObservations = new();

    private void CreateCityBookingBindings()
    {
        if (typeof(StorageTransferRequest).Assembly.ManifestModule.ModuleVersionId == CityBookingsGameModule)
        {
            ComponentType[] excluded = { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Destroyed>(),
                ComponentType.ReadOnly<Temp>() };
            cityBookingOwners = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<StorageTransferRequest>() },
                None = excluded
            });
            cityBookingCargoVehicles = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CargoTransport>() },
                None = excluded
            });
            cityBookingTruckVehicles = GetEntityQuery(new EntityQueryDesc
            {
                Any = new[] { ComponentType.ReadOnly<DeliveryTruck>(), ComponentType.ReadOnly<LayoutElement>() },
                None = excluded
            });
        }
        cityBookingState = new ValueBinding<string>(Group, "cityBookingsState", "{}");
        AddBinding(cityBookingState);
        AddBinding(new TriggerBinding(Group, "cityBookingsRefresh", () => ExecuteCityBookings(RefreshCityBookings)));
        AddBinding(new TriggerBinding<string>(Group, "cityBookingsPreview", json => ExecuteCityBookings(() => PreviewCityBookings(json))));
        AddBinding(new TriggerBinding<string>(Group, "cityBookingsApply", token => ExecuteCityBookings(() => ApplyCityBookings(token))));
        AddBinding(new TriggerBinding(Group, "cityBookingsExport", () => ExecuteCityBookings(ExportCityBookings)));
        AddBinding(new TriggerBinding<string>(Group, "cityBookingsFocus", id => ExecuteCityBookings(() => FocusCityBooking(id))));
        AddBinding(new TriggerBinding(Group, "cityBookingsCancel", () => ExecuteCityBookings(CancelCityBookingPreview)));
        AddBinding(new TriggerBinding(Group, "cityBookingsClose", CloseCityBookings));
        PublishCityBookings();
    }

    private void ExecuteCityBookings(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            CancelCityBookingPreview();
            if (!loaded || simulation.selectedSpeed != 0f)
                cityBookingSnapshot = null;
            cityBookingMessage = error.GetBaseException().Message;
            Mod.Log.Warn($"STOCK_TOOL_CITY_BOOKINGS {cityBookingMessage}");
        }
        PublishCityBookings();
    }

    private void InvalidateCityBookingSnapshot()
    {
        if (cityBookingSnapshot is { } snapshot && (!loaded || simulation.selectedSpeed != 0f ||
            snapshot.Scene != scene || snapshot.Frame != simulation.frameIndex))
        {
            cityBookingSnapshot = null;
            CancelCityBookingPreview();
            cityBookingMessage = "The city advanced. Pause and refresh the booking list.";
            PublishCityBookings();
        }
    }

    private void CloseCityBookings()
    {
        cityBookingSnapshot = null;
        cityBookingResult = null;
        if (cityBookingObservationScene != scene)
            cityBookingObservations.Clear();
        CancelCityBookingPreview();
        PublishCityBookings();
    }

    private void CancelCityBookingPreview()
    {
        cityBookingPending = null;
        cityBookingToken = "";
        cityBookingMessage = "";
    }

    private void RefreshCityBookings()
    {
        CancelCityBookingPreview();
        cityBookingResult = null;
        cityBookingSnapshot = null;
        cityBookingSnapshot = ScanCityBookings();
    }

    private void PreviewCityBookings(string json)
    {
        int snapshotScene = cityBookingSnapshot?.Scene ?? -1;
        uint? snapshotFrame = cityBookingSnapshot?.Frame;
        CancelCityBookingPreview();
        cityBookingResult = null;
        var request = ParseCityBookingRequest(json);

        var current = ScanCityBookings();
        cityBookingSnapshot = current;
        if (snapshotScene != current.Scene || snapshotFrame != current.Frame)
            throw new InvalidOperationException("The city advanced. Review the refreshed booking list.");
        var selected = SelectCityBookings(request, current);
        if (request.Ids.Length != 0 && selected.Length != request.Ids.Length ||
            request.Resources.Length != 0 && selected.Select(entry => entry.Row.Resource).Distinct().Count() != request.Resources.Length)
            throw new InvalidOperationException("The selected bookings changed. Review the refreshed booking list.");
        var review = ReviewCityBookings(request, selected.Select(entry => entry.Row).ToArray());
        cityBookingPending = new CityBookingPending(request, current, selected, review);
        cityBookingToken = review.RowCount > 0 ? Guid.NewGuid().ToString("N") : "";
    }

    private static CityBookingRequest ParseCityBookingRequest(string json)
    {
        const string message = "Choose individual bookings, specific resources or all resources.";
        if (json == null || json.Length > 262144)
            throw new InvalidOperationException(message);
        var request = JsonConvert.DeserializeObject<CityBookingRequest>(json, Json);
        if (request?.Resources == null || request.Ids == null ||
            !ValidSelection(request.Resources, 128, 128) || !ValidSelection(request.Ids, 2048, 96) ||
            (request.All ? 1 : 0) + (request.Resources.Length != 0 ? 1 : 0) + (request.Ids.Length != 0 ? 1 : 0) != 1)
            throw new InvalidOperationException(message);
        return request;

        static bool ValidSelection(string[] values, int countLimit, int lengthLimit) => values.Length <= countLimit &&
            values.All(value => !string.IsNullOrWhiteSpace(value) && value.Length <= lengthLimit) &&
            values.Distinct(StringComparer.Ordinal).Count() == values.Length;
    }

    private static CityBookingEntry[] SelectCityBookings(CityBookingRequest request, CityBookingSnapshot snapshot)
    {
        if (request.All)
            return snapshot.Entries;
        if (request.Ids.Length != 0)
        {
            var ids = new HashSet<string>(request.Ids, StringComparer.Ordinal);
            return snapshot.Entries.Where(entry => ids.Contains(entry.Row.Id)).ToArray();
        }
        var names = new HashSet<string>(request.Resources, StringComparer.Ordinal);
        return snapshot.Entries.Where(entry => names.Contains(entry.Row.Resource)).ToArray();
    }

    private static CityBookingReview ReviewCityBookings(CityBookingRequest request, CityBookingRow[] rows)
    {
        var eligible = rows.Where(row => row.CanRemove).ToArray();
        return new CityBookingReview(request.All, request.Resources, eligible.Length,
            eligible.Sum(row => row.ReleaseKg), eligible.Sum(row => row.RetainedKg),
            rows.Length - eligible.Length, rows.Where(row => !row.CanRemove).Sum(row => row.AmountKg)) { Ids = request.Ids };
    }

    private CityBookingSnapshot ScanCityBookings()
    {
        if (typeof(StorageTransferRequest).Assembly.ManifestModule.ModuleVersionId != CityBookingsGameModule)
            throw new InvalidOperationException("Citywide booking tools are unavailable for this game build.");
        RequirePaused();
        var manager = EntityManager;
        var buffers = new Dictionary<Entity, StorageTransferRequest[]>();
        var grouped = new Dictionary<CityBookingKey, CityBookingBalances>();
        using (var owners = cityBookingOwners.ToEntityArray(Allocator.Temp))
        {
            foreach (var owner in owners)
            {
                var buffer = manager.GetBuffer<StorageTransferRequest>(owner, true);
                if (buffer.Length == 0)
                    continue;
                var rows = buffer.AsNativeArray().ToArray();
                buffers.Add(owner, rows);
                CollectCityBookingRows(owner, rows, grouped);
            }
        }

        var cargo = CaptureCityCargoEvidence();
        var roadQueue = CaptureCityRoadQueue(grouped.Keys);
        var clock = World.GetExistingSystemManaged<CityBookingClock>();
        var entries = new List<CityBookingEntry>(grouped.Count);
        foreach (var pair in grouped)
        {
            var key = pair.Key;
            var amounts = pair.Value;
            if (amounts.OutgoingKg <= 0 && amounts.IncomingKg <= 0)
                continue;
            CityCargoLoad load = cargo.Get(key, Math.Max(0, amounts.IncomingKg - amounts.OutgoingKg));
            CityRoadQueueEvidence queued = roadQueue.Get(key);
            var decision = CalculateCityBookingRelease(key, amounts, load, queued);
            var booked = clock?.ReadStamp(key.From, key.To, key.Resource, key.Mode,
                amounts.OutgoingKg, amounts.IncomingKg, amounts.OutgoingCount, amounts.IncomingCount);
            string id = $"{Id(key.From)}>{Id(key.To)}:{(ulong)key.Resource}:{(int)key.Mode}";
            var row = new CityBookingRow(id, EndpointName(key.From), EndpointName(key.To), key.Resource.ToString(),
                key.Mode.ToString(), Math.Max(amounts.OutgoingKg, amounts.IncomingKg), decision.RetainedKg,
                decision.CanRemove, decision.Status,
                amounts.OutgoingCount, amounts.IncomingCount, amounts.OutgoingKg, amounts.IncomingKg)
            {
                LoadedKg = load.LoadedKg > 0 ? load.LoadedKg : null,
                TransportStatus = load.LoadedKg <= 0 ? null
                    : key.Mode == StorageTransferFlags.Car ? "On truck" : "On cargo vehicle",
                ReleaseKg = decision.ReleaseKg,
                QueuedKg = queued.QueuedKg,
                BookedFrame = booked?.Frame,
                BookedGameDate = booked?.GameDate,
                BookedGameTime = booked?.GameTime,
                BookedAgeMinutes = booked?.AgeMinutes
            };
            entries.Add(new CityBookingEntry(key, row));
        }
        uint frame = simulation.frameIndex;
        return new CityBookingSnapshot(scene, frame, entries.OrderBy(entry => entry.Key.Resource)
            .ThenBy(entry => entry.Row.From, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Row.To, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Row.Id, StringComparer.Ordinal).ToArray(), buffers)
        {
            Observations = ObserveCityBookings(entries, frame),
            RoadQueue = roadQueue
        };

        string EndpointName(Entity actor)
        {
            if (Live(actor) && manager.HasComponent<PropertyRenter>(actor))
            {
                string propertyName = Label(manager.GetComponentData<PropertyRenter>(actor).m_Property);
                if (propertyName.Length != 0)
                    return propertyName;
            }
            string name = Label(actor);
            return name.Length == 0 ? Id(actor) : name;
        }
    }

    private static void CollectCityBookingRows(Entity owner, StorageTransferRequest[] bookings,
        Dictionary<CityBookingKey, CityBookingBalances> grouped)
    {
        foreach (var booking in bookings)
        {
            if (!IsCityQueueResource(booking.m_Resource))
                continue;
            bool incoming = IsIncoming(booking.m_Flags);
            var key = new CityBookingKey(incoming ? booking.m_Target : owner, incoming ? owner : booking.m_Target,
                booking.m_Resource, booking.m_Flags & ~StorageTransferFlags.Incoming);
            grouped.TryGetValue(key, out var amounts);
            amounts.HasNegativeKg |= booking.m_Amount < 0;
            if (incoming)
            {
                amounts.IncomingCount++;
                amounts.IncomingKg += Math.Max(0, booking.m_Amount);
            }
            else
            {
                amounts.OutgoingCount++;
                amounts.OutgoingKg += Math.Max(0, booking.m_Amount);
            }
            grouped[key] = amounts;
        }
    }

    private Dictionary<CityBookingKey, CityBookingObservation> ObserveCityBookings(
        List<CityBookingEntry> entries, uint frame)
    {
        if (cityBookingObservationScene != scene)
        {
            cityBookingObservationScene = scene;
            cityBookingObservations.Clear();
        }

        // The labels and timestamps are UI evidence. They are deliberately absent
        // from the rows used to validate and commit a removal.
        var focus = new Dictionary<Entity, Entity>();
        var observations = new Dictionary<CityBookingKey, CityBookingObservation>(entries.Count);
        foreach (var entry in entries)
        {
            long? loadedKg = entry.Row.LoadedKg;
            var from = FindFocusProperty(entry.Key.From);
            var to = FindFocusProperty(entry.Key.To);
            cityBookingObservations.TryGetValue(entry.Key, out var previous);
            bool changed = previous != null && (previous.Row != entry.Row || previous.LoadedKg != loadedKg);
            observations.Add(entry.Key, new CityBookingObservation(entry.Row, from, to, loadedKg,
                previous?.FirstSeenFrame ?? frame, changed ? frame : previous?.LastObservedChangeFrame));
        }
        cityBookingObservations = observations;
        return observations;

        Entity FindFocusProperty(Entity actor)
        {
            if (focus.TryGetValue(actor, out var cached))
                return cached;
            var property = actor;
            if (Live(actor) && EntityManager.HasComponent<PropertyRenter>(actor))
                property = EntityManager.GetComponentData<PropertyRenter>(actor).m_Property;
            if (!Live(property) || !EntityManager.HasComponent<Building>(property))
                property = Entity.Null;
            focus.Add(actor, property);
            return property;
        }
    }

    private static CityBookingRow DescribeCityBooking(CityBookingSnapshot snapshot, CityBookingEntry entry)
    {
        if (!snapshot.Observations.TryGetValue(entry.Key, out var observation))
            return entry.Row;
        return entry.Row with
        {
            FromId = observation.From == Entity.Null ? null : Id(observation.From),
            ToId = observation.To == Entity.Null ? null : Id(observation.To),
            LoadedKg = observation.LoadedKg,
            TransportStatus = entry.Row.TransportStatus ??
                (observation.LoadedKg.HasValue ? "On truck (observed on this road leg)" : null),
            FirstSeenFrame = observation.FirstSeenFrame,
            LastObservedChangeFrame = observation.LastObservedChangeFrame
        };
    }

    private void FocusCityBooking(string id)
    {
        if (cityBookingSnapshot is not { } snapshot || !loaded || simulation.selectedSpeed != 0f ||
            snapshot.Scene != scene || snapshot.Frame != simulation.frameIndex)
            throw new InvalidOperationException("Pause and refresh the booking list before locating a building.");
        var found = Entity.Null;
        foreach (var entry in snapshot.Observations.Values)
        {
            if (entry.From != Entity.Null && Id(entry.From) == id)
            {
                found = entry.From;
                break;
            }
            if (entry.To != Entity.Null && Id(entry.To) == id)
            {
                found = entry.To;
                break;
            }
        }
        if (!Live(found) || !EntityManager.HasComponent<Transform>(found))
            throw new InvalidOperationException("The building cannot be located on the map.");
        var camera = World.GetExistingSystemManaged<CameraUpdateSystem>();
        var orbit = camera?.orbitCameraController;
        var active = camera?.activeCameraController;
        if (camera == null || orbit == null || active == null ||
            (ReferenceEquals(active, orbit) && orbit.followedEntity == found))
            return;
        orbit.followedEntity = found;
        orbit.TryMatchPosition(active);
        camera.activeCameraController = orbit;
    }

    private void ExportCityBookings()
    {
        var current = ScanCityBookings();
        cityBookingSnapshot = current;
        string file = WriteCityBookingExport(current, "manual", Guid.NewGuid().ToString("N"));
        cityBookingMessage = $"Exported {current.Entries.Length} bookings to ModsData/MSAStockTools/QueueExports/{file}";
    }

    private static string WriteCityBookingExport(CityBookingSnapshot snapshot, string stage, string operationId)
    {
        var now = DateTime.UtcNow;
        string folder = Path.Combine(UnityEngine.Application.persistentDataPath, "ModsData", "MSAStockTools", "QueueExports");
        Directory.CreateDirectory(folder);
        string filename = $"{now:yyyyMMdd_HHmmss_fff}_{snapshot.Scene}_{snapshot.Frame}_{stage}_{operationId}.csv";
        string path = Path.Combine(folder, filename);
        string temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, BuildCityBookingCsv(snapshot, stage, operationId, now), new UTF8Encoding(true));
            File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
        return filename;
    }

    private static string BuildCityBookingCsv(CityBookingSnapshot snapshot, string stage, string operationId, DateTime utc)
    {
        var csv = new StringBuilder();
        csv.AppendLine("utc,scene,frame,stage,operation_id,id,from_actor,to_actor,from_building,to_building,from,to,resource,mode," +
            "booked_kg,outgoing_kg,incoming_kg,outgoing_rows,incoming_rows,loaded_kg,load_status,can_remove,status," +
            "first_seen_frame,last_observed_change_frame,total_rows,releasable_kg,retained_kg,queued_kg," +
            "booked_frame,booked_game_date,booked_game_time,booked_age_minutes");
        string timestamp = utc.ToString("O", CultureInfo.InvariantCulture);
        if (snapshot.Entries.Length == 0)
            Append(timestamp, snapshot.Scene, snapshot.Frame, stage, operationId, null, null, null, null, null, null,
                null, null, null, null, null, null, null, null, null, null, null, "No bookings", null, null, 0, null, null, null,
                null, null, null, null);
        foreach (var entry in snapshot.Entries)
        {
            var row = DescribeCityBooking(snapshot, entry);
            Append(timestamp, snapshot.Scene, snapshot.Frame, stage, operationId, row.Id, Id(entry.Key.From),
                Id(entry.Key.To), row.FromId, row.ToId, row.From, row.To, row.Resource, row.Mode, row.AmountKg,
                row.OutgoingKg, row.IncomingKg, row.OutgoingCount, row.IncomingCount, row.LoadedKg, row.TransportStatus,
                row.CanRemove, row.Status, row.FirstSeenFrame, row.LastObservedChangeFrame, snapshot.Entries.Length,
                row.ReleaseKg, row.RetainedKg, row.QueuedKg, row.BookedFrame, row.BookedGameDate, row.BookedGameTime,
                row.BookedAgeMinutes);
        }
        return csv.ToString();

        void Append(params object?[] values) => csv.AppendLine(string.Join(",", values.Select(value =>
            value is string characters ? Quote(characters) : Convert.ToString(value, CultureInfo.InvariantCulture))));

        static string Quote(string value)
        {
            var text = value.TrimStart();
            if (text.Length != 0 && text[0] is '=' or '+' or '-' or '@' || value.StartsWith("\t", StringComparison.Ordinal))
                value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }

    private static bool TryExportCityBookingStage(CityBookingSnapshot snapshot, string stage, string operationId)
    {
        try
        {
            WriteCityBookingExport(snapshot, stage, operationId);
            return true;
        }
        catch (Exception error)
        {
            Mod.Log.Warn($"STOCK_TOOL_CITY_BOOKINGS_EXPORT {stage}: {error.GetBaseException().Message}");
            return false;
        }
    }

    private void ApplyCityBookings(string suppliedToken)
    {
        var pendingPlan = cityBookingPending;
        string expected = cityBookingToken;
        CancelCityBookingPreview();
        if (pendingPlan == null || expected.Length == 0 || !string.Equals(suppliedToken, expected, StringComparison.Ordinal))
            throw new InvalidOperationException("Open a new booking preview before confirming.");

        var current = ScanCityBookings();
        cityBookingSnapshot = current;
        var selected = SelectCityBookings(pendingPlan.Request, current);
        if (pendingPlan.Snapshot.Scene != current.Scene || pendingPlan.Snapshot.Frame != current.Frame ||
            !pendingPlan.Selected.SequenceEqual(selected))
            throw new InvalidOperationException("The city or bookings changed. Open a new preview.");

        var affected = PrepareCityBookingChanges(pendingPlan, current, selected);
        var waitingTrips = selected.Where(entry => entry.Row.CanRemove && entry.Row.QueuedKg > 0)
            .Select(entry => (entry.Key, entry.Row.QueuedKg)).ToArray();
        var dispatches = waitingTrips.Length == 0 ? Array.Empty<CityRoadQueueChange>() : PrepareCityRoadQueueChanges(
            pendingPlan.Snapshot.RoadQueue ?? throw new InvalidOperationException("The truck queue must be refreshed."),
            current.RoadQueue ?? throw new InvalidOperationException("The truck queue must be refreshed."), waitingTrips);
        var before = affected.Select(change => new { actor = Id(change.Actor), rows = BookingRows(change.Before) }).ToArray();
        var after = affected.Select(change => new { actor = Id(change.Actor), rows = BookingRows(change.After) }).ToArray();
        string exportId = Guid.NewGuid().ToString("N");
        bool beforeExported = TryExportCityBookingStage(current, "before-removal", exportId);
        var record = new { operation = "City booking release", scene, frame = current.Frame, pendingPlan.Review, before, after,
            dispatches, exportId, beforeExported };
        CommitWithReceipt(record, $"operation=CityRelease releaseKg={pendingPlan.Review.ReleaseKg}", "the affected buffers", () =>
        {
            foreach (var change in affected)
                WriteBuffer(EntityManager.GetBuffer<StorageTransferRequest>(change.Actor), change.After);
            WriteCityRoadQueueChanges(dispatches, rollback: false);
        }, () =>
        {
            try
            {
                WriteCityRoadQueueChanges(dispatches, rollback: true);
            }
            finally
            {
                foreach (var change in affected)
                    WriteBuffer(EntityManager.GetBuffer<StorageTransferRequest>(change.Actor), change.Before);
            }
        });

        var review = pendingPlan.Review;
        cityBookingResult = new CityBookingResult(review.RowCount, review.ReleaseKg, review.RetainedKg, review.ProtectedCount,
            review.ProtectedKg, null, null);
        cityBookingSnapshot = null;
        try
        {
            var refreshed = ScanCityBookings();
            cityBookingSnapshot = refreshed;
            bool afterExported = TryExportCityBookingStage(refreshed, "after-removal", exportId);
            if (!beforeExported || !afterExported)
                cityBookingMessage = "Bookings removed, but a full booking export could not be saved.";
            var remaining = SelectCityBookings(pendingPlan.Request, refreshed);
            cityBookingResult = cityBookingResult with
            {
                RemainingCount = remaining.Length,
                RemainingKg = remaining.Sum(entry => entry.Row.AmountKg)
            };
        }
        catch (Exception error)
        {
            Mod.Log.Warn($"STOCK_TOOL_CITY_BOOKINGS_REFRESH {error.GetBaseException().Message}");
            cityBookingMessage = "Bookings released. Refresh the list to verify the remaining queue.";
        }
    }

    private static CityBookingBufferChange[] PrepareCityBookingChanges(CityBookingPending plan, CityBookingSnapshot current,
        CityBookingEntry[] entries)
    {
        var edits = new Dictionary<Entity, Dictionary<(Entity Target, Resource Good, StorageTransferFlags Flags), CityBookingEdit>>();
        foreach (var entry in entries)
        {
            if (!entry.Row.CanRemove)
                continue;
            var key = entry.Key;
            var row = entry.Row;
            if (!IsCityQueueResource(key.Resource) || row.RetainedKg < 0 || row.RetainedKg > row.IncomingKg ||
                (row.OutgoingKg == 0 && row.ReleaseKg == 0) ||
                row.ReleaseKg != Math.Max(row.OutgoingKg, row.IncomingKg) - row.RetainedKg)
                throw new InvalidOperationException("The released booking amounts changed. Open a new preview.");
            if (row.OutgoingCount > 0)
                Schedule(key.From, (key.To, key.Resource, key.Mode),
                    new CityBookingEdit(row.OutgoingKg, row.OutgoingCount, 0));
            if (row.IncomingCount > 0)
                Schedule(key.To, (key.From, key.Resource, key.Mode | StorageTransferFlags.Incoming),
                    new CityBookingEdit(row.IncomingKg, row.IncomingCount, row.RetainedKg));
        }

        var changes = new List<CityBookingBufferChange>(edits.Count);
        foreach (var item in edits)
        {
            var before = current.Buffers[item.Key];
            if (!plan.Snapshot.Buffers[item.Key].SequenceEqual(before))
                throw new InvalidOperationException("A booking buffer changed. Open a new preview.");
            var after = new List<StorageTransferRequest>(before.Length);
            var applied = new Dictionary<(Entity Target, Resource Good, StorageTransferFlags Flags), CityBookingEdit>();
            foreach (var original in before)
            {
                var row = original;
                var rowKey = (row.m_Target, row.m_Resource, row.m_Flags);
                if (item.Value.TryGetValue(rowKey, out CityBookingEdit edit))
                {
                    if (row.m_Amount < 0)
                        throw new InvalidOperationException("A verified booking amount changed. Open a new preview.");
                    applied.TryGetValue(rowKey, out CityBookingEdit progress);
                    int retainedHere = (int)Math.Min(int.MaxValue, Math.Max(0, edit.RetainedKg - progress.RetainedKg));
                    applied[rowKey] = new CityBookingEdit(progress.ExpectedKg + row.m_Amount,
                        progress.ExpectedRows + 1, progress.RetainedKg + retainedHere);
                    if (retainedHere == 0)
                        continue;
                    row.m_Amount = retainedHere;
                }
                after.Add(row);
            }
            foreach (var edit in item.Value)
                if (!applied.TryGetValue(edit.Key, out CityBookingEdit result) || result != edit.Value)
                    throw new InvalidOperationException("The verified booking rows could not be located.");
            changes.Add(new CityBookingBufferChange(item.Key, before, after.ToArray()));
        }
        return changes.ToArray();

        void Schedule(Entity actor, (Entity Target, Resource Good, StorageTransferFlags Flags) key, CityBookingEdit edit)
        {
            if (!edits.TryGetValue(actor, out var rows))
                edits.Add(actor, rows = new());
            if (!rows.TryAdd(key, edit))
                throw new InvalidOperationException("The same booking cannot be released twice.");
        }
    }

    private void PublishCityBookings()
    {
        if (cityBookingState == null)
            return;
        var snapshot = cityBookingSnapshot;
        var rows = snapshot?.Entries.Select(entry => DescribeCityBooking(snapshot, entry)).ToArray() ?? Array.Empty<CityBookingRow>();
        cityBookingState.Update(JsonConvert.SerializeObject(new
        {
            ready = cityBookingSnapshot != null,
            paused = loaded && simulation.selectedSpeed == 0f,
            frame = cityBookingSnapshot?.Frame,
            message = cityBookingMessage,
            rows,
            goods = rows.Select(row => row.Resource).Distinct().ToArray(),
            preview = cityBookingPending?.Review,
            token = cityBookingToken,
            result = cityBookingResult
        }, Json));
    }
}
