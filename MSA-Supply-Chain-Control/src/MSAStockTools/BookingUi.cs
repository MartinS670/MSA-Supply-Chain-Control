using System;
using System.Collections.Generic;
using System.Linq;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Vehicles;
using Newtonsoft.Json;
using Unity.Collections;
using Unity.Entities;

namespace MSA.StockTools;

public sealed partial class StockToolUi
{
    private sealed class BookingRequest
    {
        public string Source { get; set; } = "";
        public string Resource { get; set; } = "";
        public string Id { get; set; } = "";
    }

    private sealed record BookingSelection(string Id, Entity Anchor, Entity Counterparty, Resource Resource, int Amount,
        StorageTransferFlags Flags, string Terminal, uint Frame, bool AtDestination = false, string Status = "")
    {
        internal bool Incoming => IsIncoming(Flags);
        internal StorageTransferFlags Mode => Flags & ~StorageTransferFlags.Incoming;
        internal Entity FromActor => Incoming ? Counterparty : Anchor;
        internal Entity ToActor => Incoming ? Anchor : Counterparty;
    }

    private sealed record BookingScope(IReadOnlyCollection<Resource> Resources,
        bool IncludeDestination = false, bool SourceOutgoing = false)
    {
        internal bool Blocked => IncludeDestination || SourceOutgoing;
    }

    private sealed class BookingEndpoint(Entity actor, Entity property, StorageTransferRequest[] rows)
    {
        private Dictionary<(Entity Target, Resource Good, StorageTransferFlags Flags), int>? indices;
        internal Entity Actor => actor;
        internal Entity Property => property;
        internal StorageTransferRequest[] Rows => rows;

        internal (int Index, int Amount) Match(Entity target, Resource good, StorageTransferFlags flags)
        {
            indices ??= IndexBookings();
            if (!indices.TryGetValue((target, good, flags), out int index))
                throw new InvalidOperationException("Matching booking missing or already in transit");
            if (index < 0 || rows[index].m_Amount <= 0)
                throw new InvalidOperationException("Duplicate booking or invalid quantity");
            return (index, rows[index].m_Amount);
        }

        private Dictionary<(Entity Target, Resource Good, StorageTransferFlags Flags), int> IndexBookings()
        {
            var result = new Dictionary<(Entity Target, Resource Good, StorageTransferFlags Flags), int>();
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                var key = (row.m_Target, row.m_Resource, row.m_Flags);
                if (!result.TryAdd(key, i))
                    result[key] = -1;
            }
            return result;
        }
    }

    private BookingScope? bookingScope;
    private string bookingResource = "";
    private string[] bookingGoods = Array.Empty<string>();
    private BookingSelection[] bookingRows = Array.Empty<BookingSelection>();

    private void ForgetBookingRows()
    {
        bookingScope = null;
        bookingResource = "";
        bookingRows = Array.Empty<BookingSelection>();
    }

    private void ClearBookings()
    {
        ForgetBookingRows();
        bookingGoods = Array.Empty<string>();
    }

    private static bool IsIncoming(StorageTransferFlags flags) =>
        (flags & StorageTransferFlags.Incoming) != 0;

    private static bool IsListedBooking(StorageTransferRequest row) =>
        row.m_Amount > 0 && row.m_Target != Entity.Null && Goods.Contains(row.m_Resource) &&
        (row.m_Flags & ~StorageTransferFlags.Incoming) is StorageTransferFlags.Car or StorageTransferFlags.Transport;

    private void UpdateBookingGoods(IReadOnlyList<StorageTransferRequest> rows) =>
        bookingGoods = Names(rows.Where(IsListedBooking).Select(row => row.m_Resource));

    private void RefreshBookings(string json)
    {
        var request = ReadBookingRequest(json);
        pending = null;
        token = "";
        ForgetBookingRows();

        var resources = Array.Empty<Resource>();
        if (request.Resource.Length != 0)
        {
            if (!Enum.TryParse(request.Resource, false, out Resource goods) || !Goods.Contains(goods) ||
                goods.ToString() != request.Resource)
                throw new InvalidOperationException("Choose a resource with a freight booking.");
            resources = new[] { goods };
        }
        LoadBookingRows(new BookingScope(resources));
        message = "";
    }

    private void LoadBookingRows(BookingScope scope)
    {
        RequirePaused();
        var sourceEndpoint = ReadBookingEndpoint(source, allowSignature: true);
        var endpoints = new Dictionary<Entity, BookingEndpoint?> { [sourceEndpoint.Actor] = sourceEndpoint };
        var activity = new BookingActivity(this);
        var bookings = new List<BookingSelection>();
        uint frame = simulation.frameIndex;

        if (!scope.IncludeDestination)
            AddRows(sourceEndpoint, false);
        if (scope.IncludeDestination)
            AddRows(ReadBookingEndpoint(destination), true);

        bookingRows = bookings.OrderBy(row => row.Incoming ? 0 : 1)
            .ThenBy(row => row.Terminal, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Resource)
            .ThenByDescending(row => row.Amount)
            .ToArray();
        UpdateBookingGoods(sourceEndpoint.Rows);
        bookingScope = scope;
        bookingResource = !scope.Blocked && scope.Resources.Count == 1 ? scope.Resources.First().ToString() : "";

        void AddRows(BookingEndpoint anchor, bool atDestination)
        {
            endpoints[anchor.Actor] = anchor;
            foreach (var row in anchor.Rows)
            {
                if (!IsListedBooking(row) ||
                    (!atDestination && scope.Resources.Count > 0 && !scope.Resources.Contains(row.m_Resource)) ||
                    (scope.Blocked && IsIncoming(row.m_Flags) != atDestination))
                    continue;

                var other = FindBookingEndpoint(row.m_Target);
                var property = other?.Property;
                if (property == null && Live(row.m_Target) && EntityManager.HasComponent<PropertyRenter>(row.m_Target))
                    property = EntityManager.GetComponentData<PropertyRenter>(row.m_Target).m_Property;
                string label = Label(property ?? row.m_Target);
                var selection = new BookingSelection(Guid.NewGuid().ToString("N"), anchor.Actor, row.m_Target, row.m_Resource,
                    row.m_Amount, row.m_Flags, label.Length != 0 ? label : Id(row.m_Target), frame, atDestination);
                string status = BookingStatus(selection, anchor, other, activity);
                bookings.Add(selection with { Status = status });
            }
        }

        BookingEndpoint? FindBookingEndpoint(Entity entity)
        {
            if (endpoints.TryGetValue(entity, out var cached))
                return cached;
            BookingEndpoint? endpoint = null;
            try
            {
                var resolved = ReadBookingEndpoint(entity);
                if (resolved.Actor == entity)
                    endpoint = resolved;
            }
            catch (InvalidOperationException)
            {
                // Keep the reservation visible when its counterparty cannot be verified.
            }
            endpoints[entity] = endpoint;
            return endpoint;
        }
    }

    private BookingEndpoint ReadBookingEndpoint(Entity selection, bool allowSignature = false)
    {
        var endpoint = Resolve(selection, allowSignature);
        return new BookingEndpoint(endpoint.Actor, endpoint.Property, ReadBookings(endpoint.Actor));
    }

    private static string BookingStatus(BookingSelection selection, BookingEndpoint anchor,
        BookingEndpoint? other, BookingActivity activity)
    {
        if (other == null || anchor.Actor == other.Actor || anchor.Property == other.Property)
            return "Counterparty unverified";
        try
        {
            CheckRelease(selection.Incoming ? other : anchor, selection.Incoming ? anchor : other,
                selection.Resource, selection.Mode, activity);
            return "";
        }
        catch (InvalidOperationException error)
        {
            return error.Message;
        }
    }

    private BookingRequest ReadBookingRequest(string json)
    {
        if (json == null || json.Length > 1024)
            throw new InvalidOperationException("Select a freight booking.");
        var request = JsonConvert.DeserializeObject<BookingRequest>(json, Json);
        if (request == null || !loaded || !Live(source) || request.Source != Id(source) ||
            request.Resource == null)
            throw new InvalidOperationException("The selected terminal changed. Open the booking list again.");
        return request;
    }

    private void PreviewBooking(string json)
    {
        var request = ReadBookingRequest(json);
        var booking = !string.IsNullOrEmpty(request.Id)
            ? bookingRows.SingleOrDefault(row => row.Id == request.Id && row.Resource.ToString() == request.Resource)
            : null;
        if (booking == null)
            throw new InvalidOperationException("The selected booking is no longer listed. Refresh bookings and select it again.");
        if (booking.Status.Length != 0)
            throw new InvalidOperationException(booking.Status);

        destinationPicker.Stop();
        PreparePreview(new Request
        {
            Operation = Operation.Release,
            Resource = request.Resource,
            Source = request.Source,
            SelectedBooking = booking
        });
    }

    private void RefreshAfterBookingRelease()
    {
        if (bookingScope == null)
            return;
        try { LoadBookingRows(bookingScope); }
        catch (Exception error)
        {
            ClearBookings();
            Mod.Log.Warn($"STOCK_TOOL_BOOKING_REFRESH {error.GetBaseException().Message}");
        }
    }

    private static (int Outgoing, int Incoming, int Amount, int Retained) CheckRelease(
        BookingEndpoint from, BookingEndpoint to, Resource good, StorageTransferFlags mode, BookingActivity activity)
    {
        if (mode == StorageTransferFlags.Transport && activity.LoadingMayUse(from.Actor, good))
            throw new InvalidOperationException("Loading in progress");
        var outgoing = from.Match(to.Actor, good, mode);
        var incoming = to.Match(from.Actor, good, mode | StorageTransferFlags.Incoming);
        int retained = StockRules.IncomingAfterRelease(outgoing.Amount, incoming.Amount);
        if (mode == StorageTransferFlags.Car)
            RequireUnstartedRoadBooking(retained, retained == 0 && activity.RoadTransferMayHaveStarted(from, to, good));
        return (outgoing.Index, incoming.Index, outgoing.Amount, retained);
    }

    private static void RequireUnstartedRoadBooking(int retained, bool mayHaveStarted)
    {
        if (retained != 0 || mayHaveStarted)
            throw new InvalidOperationException("Truck queued or in transit");
    }

    // One activity snapshot per paused review. It is freshly checked again on removal.
    private sealed class BookingActivity(StockToolUi ui)
    {
        private HashSet<(Entity Station, Resource Good)>? loading;
        private HashSet<(Entity Owner, Entity Target, Resource Good)>? loadedTrucks;
        private readonly Dictionary<Entity, HashSet<(Entity Target, Resource Good)>> tripNeeds = new();
        private readonly EntityQuery? cityTruckVehicles;

        internal BookingActivity(StockToolUi ui, EntityQuery cityTruckVehicles) : this(ui) =>
            this.cityTruckVehicles = cityTruckVehicles;

        internal bool LoadingMayUse(Entity source, Resource good)
        {
            loading ??= CaptureLoading();
            return loading.Contains((Entity.Null, good)) || loading.Contains((source, good));
        }

        internal bool RoadTransferMayHaveStarted(BookingEndpoint from, BookingEndpoint to, Resource good)
        {
            if (TripAlreadyQueued(from.Actor, to, good) ||
                (from.Property != from.Actor && TripAlreadyQueued(from.Property, to, good)))
                return true;

            loadedTrucks ??= CaptureTrucks();
            return HasTruckTo(to.Actor) || (to.Actor != to.Property && HasTruckTo(to.Property)) ||
                (cityTruckVehicles.HasValue && HasTruckTo(Entity.Null));

            bool HasTruckTo(Entity target) => loadedTrucks.Contains((from.Actor, target, good)) ||
                loadedTrucks.Contains((from.Property, target, good)) ||
                loadedTrucks.Contains((Entity.Null, target, good));
        }

        private bool TripAlreadyQueued(Entity origin, BookingEndpoint to, Resource good)
        {
            if (!tripNeeds.TryGetValue(origin, out var queued))
            {
                queued = new HashSet<(Entity Target, Resource Good)>();
                var manager = ui.EntityManager;
                if (manager.HasBuffer<TripNeeded>(origin))
                    foreach (var trip in manager.GetBuffer<TripNeeded>(origin, true))
                        if (trip.m_Data > 0)
                            queued.Add((trip.m_TargetAgent, trip.m_Resource));
                tripNeeds.Add(origin, queued);
            }
            return queued.Contains((to.Actor, good)) || queued.Contains((to.Property, good));
        }

        private HashSet<(Entity Station, Resource Good)> CaptureLoading()
        {
            var loading = new HashSet<(Entity Station, Resource Good)>();
            using var vehicles = ui.loadingVehicles.ToEntityArray(Allocator.Temp);
            foreach (var vehicle in vehicles)
            {
                if (cityTruckVehicles.HasValue && IsDummyCargo(vehicle))
                    continue;
                var station = ui.LoadingStation(vehicle);
                foreach (var row in ui.EntityManager.GetBuffer<LoadingResources>(vehicle, true))
                    if (row.m_Amount > 0)
                        loading.Add((station, row.m_Resource));
            }
            return loading;

            bool IsDummyCargo(Entity vehicle)
            {
                var manager = ui.EntityManager;
                if (manager.HasComponent<Controller>(vehicle))
                {
                    var controller = manager.GetComponentData<Controller>(vehicle).m_Controller;
                    if (ui.Live(controller) && manager.HasComponent<CargoTransport>(controller))
                        vehicle = controller;
                }
                return manager.HasComponent<CargoTransport>(vehicle) &&
                    (manager.GetComponentData<CargoTransport>(vehicle).m_State & CargoTransportFlags.DummyTraffic) != 0;
            }
        }

        private HashSet<(Entity Owner, Entity Target, Resource Good)> CaptureTrucks()
        {
            if (cityTruckVehicles is { } cityVehicles)
                return CaptureCityTrucks(cityVehicles);
            var result = new HashSet<(Entity Owner, Entity Target, Resource Good)>();
            var manager = ui.EntityManager;
            using var vehicles = ui.trucks.ToEntityArray(Allocator.Temp);
            foreach (var vehicle in vehicles)
            {
                var target = manager.GetComponentData<Target>(vehicle).m_Target;
                var owner = manager.HasComponent<Owner>(vehicle)
                    ? manager.GetComponentData<Owner>(vehicle).m_Owner : Entity.Null;
                AddTruck(vehicle, owner, target);
                if (manager.HasBuffer<LayoutElement>(vehicle))
                    foreach (var part in manager.GetBuffer<LayoutElement>(vehicle, true))
                        AddTruck(part.m_Vehicle, owner, target);
            }
            return result;

            void AddTruck(Entity vehicle, Entity owner, Entity target)
            {
                if (!ui.Live(vehicle) || !manager.HasComponent<DeliveryTruck>(vehicle))
                    return;
                var truck = manager.GetComponentData<DeliveryTruck>(vehicle);
                if (truck.m_Amount > 0 && (truck.m_State & DeliveryTruckFlags.TransactionCancelled) == 0)
                    result.Add((owner, target, truck.m_Resource));
            }
        }

        private HashSet<(Entity Owner, Entity Target, Resource Good)> CaptureCityTrucks(EntityQuery query)
        {
            var result = new HashSet<(Entity Owner, Entity Target, Resource Good)>();
            var foundParts = new HashSet<Entity>();
            var manager = ui.EntityManager;
            using var vehicles = query.ToEntityArray(Allocator.Temp);
            foreach (var vehicle in vehicles)
            {
                if (!manager.HasBuffer<LayoutElement>(vehicle))
                    continue;
                var (owner, target) = Endpoints(vehicle);
                AddTruck(vehicle, owner, target);
                foreach (var part in manager.GetBuffer<LayoutElement>(vehicle, true))
                    AddTruck(part.m_Vehicle, owner, target);
            }
            foreach (var vehicle in vehicles)
            {
                if (foundParts.Contains(vehicle))
                    continue;
                var (owner, target) = Endpoints(vehicle);
                AddTruck(vehicle, owner, target);
            }
            return result;

            (Entity, Entity) Endpoints(Entity vehicle)
            {
                var owner = manager.HasComponent<Owner>(vehicle)
                    ? manager.GetComponentData<Owner>(vehicle).m_Owner : Entity.Null;
                var target = manager.HasComponent<Target>(vehicle)
                    ? manager.GetComponentData<Target>(vehicle).m_Target : Entity.Null;
                if (!IsKnownEndpoint(target))
                    target = ui.LoadingStation(vehicle);
                return (owner, target);
            }

            bool IsKnownEndpoint(Entity endpoint) => ui.Live(endpoint) &&
                (manager.HasComponent<Building>(endpoint) || manager.HasComponent<PropertyRenter>(endpoint) ||
                    manager.HasComponent<StorageCompany>(endpoint));

            void AddTruck(Entity vehicle, Entity owner, Entity target)
            {
                if (!ui.Live(vehicle) || !manager.HasComponent<DeliveryTruck>(vehicle))
                    return;
                foundParts.Add(vehicle);
                var truck = manager.GetComponentData<DeliveryTruck>(vehicle);
                if (truck.m_Amount <= 0 || (truck.m_State & DeliveryTruckFlags.TransactionCancelled) != 0)
                    return;
                if ((truck.m_State & DeliveryTruckFlags.StorageTransfer) != 0)
                {
                    if (!IsKnownEndpoint(owner))
                        owner = Entity.Null;
                    if (!IsKnownEndpoint(target))
                        target = Entity.Null;
                }
                result.Add((owner, target, truck.m_Resource));
            }
        }
    }
}
