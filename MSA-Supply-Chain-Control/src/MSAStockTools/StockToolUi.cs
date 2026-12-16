using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using Colossal.Serialization.Entities;
using Colossal.UI.Binding;
using Game;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Simulation;
using Game.UI;
using Game.UI.InGame;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Unity.Entities;

namespace MSA.StockTools;

public sealed partial class StockToolUi : UISystemBase
{
    private const string Group = "MSAStockTools";
    private static readonly JsonSerializerSettings Json = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver(),
        MaxDepth = 12
    };

    private SelectedInfoUISystem selected = null!;
    private SimulationSystem simulation = null!;
    private NameSystem names = null!;
    private ValueBinding<string> state = null!;
    private bool loaded;
    private int scene;
    private Entity source;
    private Entity destination;
    private StockDestinationPicker destinationPicker;
    private Plan? pending;
    private string token = "";
    private string message = "";
    private string[] directGoods = Array.Empty<string>();
    private string[] emptyGoods = Array.Empty<string>();
    private string[] releaseGoods = Array.Empty<string>();

    private enum Operation { Direct = 1, Empty = 2, Release = 3 }
    private sealed class Request
    {
        public Operation Operation { get; set; }
        public string Resource { get; set; } = "";
        public int Kilograms { get; set; }
        public string Source { get; set; } = "";
        [DefaultValue("Direct")]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public string Mode { get; set; } = "Direct";
        [JsonIgnore]
        public BookingSelection? SelectedBooking { get; set; }
    }
    private sealed record Change(Resource Resource, int Amount, int Stock, long Protected, int Destination);
    private sealed record Booking(string Target, string Resource, int Amount, int Flags);
    private sealed record Plan(int Scene, uint Frame, Operation Operation, Request Request,
        Endpoint From, Endpoint? To, long Used, long Incoming, Change[] Changes, Booking[] SourceBookings,
        Booking[] DestinationBookings, int ReleaseKg, int RetainedKg);
    private sealed record Endpoint(string Property, string Actor, string Prefab, int Capacity,
        Resource Supports, Resource[] Goods, int[] Inventory);
    private sealed record Prepared(Plan Plan, Entity From, Entity To, Resources[] SourceStock, Resources[] DestinationStock,
        StorageTransferRequest[] SourceBookingRows, StorageTransferRequest[] DestinationBookingRows,
        int OutgoingIndex, int IncomingIndex);

    private sealed class StockBlockedException(string explanation, BookingScope scope) : InvalidOperationException(explanation)
    {
        internal BookingScope Scope { get; } = scope;
    }

    protected override void OnCreate()
    {
        base.OnCreate();
        selected = World.GetOrCreateSystemManaged<SelectedInfoUISystem>();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        names = World.GetOrCreateSystemManaged<NameSystem>();
        CreateQueries();
        state = new ValueBinding<string>(Group, "state", "{}");
        AddBinding(state);
        AddBinding(new TriggerBinding<string>(Group, "selection", role => Execute("selection", () => SetSelection(role))));
        AddBinding(new TriggerBinding<string>(Group, "source", identity => Execute("source", () => SetBuildingSource(identity))));
        AddBinding(new TriggerBinding(Group, "pickDestination", () => Execute("pickDestination", ToggleDestinationPick)));
        AddBinding(new TriggerBinding<string>(Group, "preview", json => Execute("preview", () => Preview(json))));
        AddBinding(new TriggerBinding<string>(Group, "bookings", json => Execute("bookings", () => RefreshBookings(json))));
        AddBinding(new TriggerBinding<string>(Group, "previewBooking", json => Execute("previewBooking", () => PreviewBooking(json))));
        AddBinding(new TriggerBinding<string>(Group, "apply", value => Execute("apply", () => Apply(value))));
        AddBinding(new TriggerBinding(Group, "reset", Reset));
        AddBinding(new TriggerBinding(Group, "cancel", Cancel));
        CreateCityBookingBindings();
        Publish();
    }

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        loaded = false;
        scene++;
        CloseCityBookings();
        Reset();
        base.OnGamePreload(purpose, mode);
    }

    protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
    {
        base.OnGameLoadingComplete(purpose, mode);
        loaded = mode == GameMode.Game;
    }

    protected override void OnUpdate()
    {
        InvalidateCityBookingSnapshot();
        if (!destinationPicker.Active)
            return;
        if (!loaded || simulation.selectedSpeed != 0f)
        {
            destinationPicker.Stop();
            message = "Pause the simulation before selecting a destination.";
            Publish();
            return;
        }

        var choice = selected.selectedEntity;
        if (destinationPicker.Observe(choice))
            Execute("destinationSelection", () => SetDestination(choice));
    }

    private void Execute(string command, Action action)
    {
        try
        {
            action();
        }
        catch (Exception error)
        {
            pending = null;
            token = "";
            message = error.GetBaseException().Message;
            if (error is StockBlockedException blocked)
            {
                try
                {
                    LoadBookingRows(blocked.Scope);
                    if (bookingRows.Length == 0)
                        message += " No matching freight booking can be removed here.";
                }
                catch (Exception reviewError)
                {
                    ForgetBookingRows();
                    Mod.Log.Warn($"STOCK_TOOL_BOOKING_REFRESH {reviewError.GetBaseException().Message}");
                }
            }
            Mod.Log.Warn($"STOCK_TOOL_REJECT command={command} {message}");
        }
        Publish();
    }

    private void Cancel()
    {
        destinationPicker.Stop();
        pending = null;
        token = "";
        message = "Operation cancelled.";
        Publish();
    }

    private void Reset()
    {
        destinationPicker.Stop();
        source = Entity.Null;
        destination = Entity.Null;
        pending = null;
        token = "";
        message = "";
        directGoods = emptyGoods = releaseGoods = Array.Empty<string>();
        ClearBookings();
        Publish();
    }

    private void RequirePaused()
    {
        if (!loaded || simulation.selectedSpeed != 0f)
            throw new InvalidOperationException("Load the city and pause the simulation first.");
        if (AppDomain.CurrentDomain.GetAssemblies().Any(assembly =>
            string.Equals(assembly.GetName().Name, "Cargo2Sprint1", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Close the game and disable Cargo 2 before using standalone stock tools.");
        EntityManager.CompleteAllTrackedJobs();
    }

    private void SetSelection(string role)
    {
        if (role == "source")
        {
            RequirePaused();
            pending = null;
            token = "";
            SetSource(selected.selectedEntity, allowSignature: true);
        }
        else if (role == "destination")
        {
            SetDestination(selected.selectedEntity);
        }
        else
            throw new InvalidOperationException("Choose source or destination.");
    }

    private void ToggleDestinationPick()
    {
        if (destinationPicker.Active)
        {
            destinationPicker.Stop();
            message = "Destination selection cancelled.";
            return;
        }
        RequirePaused();
        if (!Live(source))
            throw new InvalidOperationException("Select the source building first.");

        pending = null;
        token = "";
        ForgetBookingRows();
        destinationPicker.Start(selected.selectedEntity);
        message = "Click a different Cargo terminal or warehouse on the map.";
        Mod.Log.Info($"STOCK_TOOL_DESTINATION_PICK source={Id(source)}");
    }

    private void SetDestination(Entity choice)
    {
        RequirePaused();
        if (destinationPicker.Active && !Live(source))
        {
            destinationPicker.Stop();
            throw new InvalidOperationException("Select the source building again.");
        }
        var target = Resolve(choice, false).Property;
        if (target == source)
            throw new InvalidOperationException("Select different source and destination buildings.");
        pending = null;
        token = "";
        ForgetBookingRows();
        destination = target;
        destinationPicker.Stop();
        message = "Destination selected.";
        Mod.Log.Info($"STOCK_TOOL_DESTINATION_SELECTED source={Id(source)} destination={Id(destination)}");
    }

    private void SetBuildingSource(string identity)
    {
        RequirePaused();
        int separator = identity == null ? -1 : identity.IndexOf(':');
        if (identity == null || separator <= 0 ||
            !int.TryParse(identity.Substring(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            !int.TryParse(identity.Substring(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int version) ||
            index <= 0 || version <= 0)
            throw new InvalidOperationException("Select an existing cargo terminal or warehouse.");

        SetSource(new Entity { Index = index, Version = version }, allowSignature: false);
        destination = Entity.Null;
        pending = null;
        token = "";
    }

    private void SetSource(Entity selection, bool allowSignature)
    {
        var endpoint = Resolve(selection, allowSignature);
        var stock = ReadInventory(endpoint.Actor);
        directGoods = Names(stock.Where(row => row.Value > 0 && IsDirectResource(row.Key)).Select(row => row.Key));
        emptyGoods = Names(stock.Where(row => row.Value > 0 && IsPhysicalGood(row.Key)).Select(row => row.Key));
        var bookings = ReadBookings(endpoint.Actor);
        releaseGoods = Names(bookings.Where(row => row.m_Amount > 0 &&
            row.m_Flags == StorageTransferFlags.Transport && Goods.Contains(row.m_Resource)).Select(row => row.m_Resource));
        ClearBookings();
        UpdateBookingGoods(bookings);
        source = endpoint.Property;
        destinationPicker.Stop();
        message = "Source selected.";
    }

    private static string[] Names(System.Collections.Generic.IEnumerable<Resource> resources) =>
        resources.Distinct().Select(resource => resource.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private void Preview(string json)
    {
        if (destinationPicker.Active)
            throw new InvalidOperationException("Finish or cancel destination selection first.");
        if (json == null || json.Length > 1024)
            throw new InvalidOperationException("Select an action and resource.");
        var request = JsonConvert.DeserializeObject<Request>(json, Json)
            ?? throw new InvalidOperationException("Select an action and resource.");
        if (!string.IsNullOrEmpty(request.Source) && request.Source != Id(source))
            throw new InvalidOperationException("The stock source changed. Select the building again.");
        ForgetBookingRows();
        PreparePreview(request);
    }

    private void PreparePreview(Request request)
    {
        pending = Build(request).Plan;
        token = Guid.NewGuid().ToString("N");
        message = "Review the quantities and confirm.";
    }

    private Prepared Build(Request request)
    {
        RequirePaused();
        if (request.Operation is not (Operation.Direct or Operation.Empty or Operation.Release) || request.Kilograms < 0)
            throw new InvalidOperationException("Invalid stock operation or quantity.");
        RequireDirectMode(request);
        bool empty = request.Operation == Operation.Empty;
        bool all = request.Resource == "ALL";
        if (all && (request.Operation != Operation.Direct || request.Kilograms != 0))
            throw new InvalidOperationException("All resources requires Direct and whole unbooked stock.");

        Resource single = Resource.NoResource;
        if (!all && (!Enum.TryParse(request.Resource, false, out single) ||
            !(request.Operation == Operation.Direct ? IsDirectResource(single) : IsPhysicalGood(single))))
            throw new InvalidOperationException("Select a physical resource.");

        var selectedBooking = request.SelectedBooking;
        if (selectedBooking != null)
        {
            if (simulation.frameIndex != selectedBooking.Frame)
                throw new InvalidOperationException("Simulation advanced. Refresh bookings and select again.");
            var anchor = selectedBooking.AtDestination ? destination : source;
            if (request.Source != Id(source) || Resolve(anchor, false).Actor != selectedBooking.Anchor)
                throw new InvalidOperationException("The stock selection changed. Refresh bookings and select again.");
        }
        var from = Resolve(selectedBooking?.FromActor ?? source, empty);
        var to = empty ? default : Resolve(selectedBooking?.ToActor ?? destination, false);
        if (selectedBooking != null && (from.Actor != selectedBooking.FromActor || to.Actor != selectedBooking.ToActor))
            throw new InvalidOperationException("The booking endpoints changed. Refresh bookings and select again.");
        if (!empty && (from.Property == to.Property || from.Actor == to.Actor))
            throw new InvalidOperationException("Select different source and destination buildings.");

        var aRows = ReadBookings(from.Actor);
        var bRows = empty ? Array.Empty<StorageTransferRequest>() : ReadBookings(to.Actor);
        var aStock = ReadInventory(from.Actor);
        var bStock = empty ? new System.Collections.Generic.Dictionary<Resource, int>() : ReadInventory(to.Actor);
        var aNative = EntityManager.GetBuffer<Resources>(from.Actor, true).AsNativeArray().ToArray();
        var bNative = empty ? Array.Empty<Resources>() : EntityManager.GetBuffer<Resources>(to.Actor, true).AsNativeArray().ToArray();

        int outgoingIndex = -1;
        int incomingIndex = -1;
        int release = 0;
        int retained = 0;
        long used = 0;
        long incoming = 0;
        Change[] changes;
        if (request.Operation == Operation.Release)
        {
            if (request.Kilograms != 0 || single == Resource.Garbage)
                throw new InvalidOperationException("Select the resource for the entire freight booking pair.");
            var flags = selectedBooking?.Mode ?? StorageTransferFlags.Transport;
            (outgoingIndex, incomingIndex, release, retained) =
                CheckRelease(new BookingEndpoint(from.Actor, from.Property, aRows),
                    new BookingEndpoint(to.Actor, to.Property, bRows), single, flags, new BookingActivity(this));
            if (selectedBooking != null &&
                selectedBooking.Amount != (selectedBooking.Incoming ? bRows[incomingIndex].m_Amount : release))
                throw new InvalidOperationException("The booking quantity changed. Refresh bookings and select again.");
            changes = Array.Empty<Change>();
        }
        else
        {
            var selectedGoods = all
                ? aStock.Where(row => row.Value > 0 && IsDirectResource(row.Key)).Select(row => row.Key).OrderBy(x => x).ToArray()
                : new[] { single };
            if (!empty && aStock.Any(row => row.Value > 0 && row.Key != Resource.Money && !IsInventoryResource(row.Key) && all))
                throw new InvalidOperationException("The source has a resource outside the supported set. Select individual resources.");
            var commitments = ReadCommitments(from.Actor, to.Actor, from.Property, to.Property, aRows, bRows, selectedGoods);
            used = bStock.Where(row => row.Key != Resource.Money).Sum(row => (long)row.Value);
            incoming = commitments.Incoming;
            var moves = new List<Change>();
            var protectedGoods = new List<Resource>();
            foreach (var good in selectedGoods)
            {
                if (!empty && (to.Supports & good) == 0)
                    throw new InvalidOperationException($"The destination cannot store {good}.");
                aStock.TryGetValue(good, out int stock);
                bStock.TryGetValue(good, out int targetStock);
                commitments.Outgoing.TryGetValue(good, out long protectedStock);
                int free = StockRules.Available(stock, protectedStock, 0, clamp: false);
                if (!empty && request.Kilograms > stock)
                    throw new InvalidOperationException($"Only {Tons(stock)} t of {good} is in stock at the source.");
                if (!empty && StockRules.BookingBlocksMove(stock, free, request.Kilograms))
                    throw SourceBookingBlock(new[] { good }, stock, free);
                if (free == 0 && stock > 0)
                    protectedGoods.Add(good);
                int amount = StockRules.Available(stock, protectedStock, request.Kilograms, empty);
                if (amount == 0)
                    continue;
                if (!empty)
                    StockRules.RequireRepresentableDestinationStock(targetStock, amount);
                moves.Add(new Change(good, amount, stock, Math.Min(stock, protectedStock), targetStock));
            }
            if (moves.Count == 0 && protectedGoods.Count > 0)
                throw SourceBookingBlock(protectedGoods, protectedGoods.Sum(good => (long)aStock[good]), 0);
            if (moves.Count == 0)
                throw new InvalidOperationException("No unbooked stock is available.");
            changes = moves.ToArray();
            if (!empty)
                StockRules.RequireRepresentableDestinationStock(used + incoming, changes.Sum(row => (long)row.Amount));
            if (HasUnsettledRequest(from.Actor) || (!empty && HasUnsettledRequest(to.Actor)))
                throw new InvalidOperationException("A stock endpoint has a pending trade or route. Review again after it settles.");
        }

        return new Prepared(new Plan(scene, simulation.frameIndex, request.Operation, request,
            Describe(from, aNative), empty ? null : Describe(to, bNative), used, incoming, changes, BookingRows(aRows),
            BookingRows(bRows), release, retained), from.Actor, to.Actor, aNative, bNative, aRows, bRows,
            outgoingIndex, incomingIndex);
    }

    private static StockBlockedException SourceBookingBlock(IReadOnlyCollection<Resource> resources, long stock, int free) =>
        new($"There is {Tons(free)} t free and {Tons(stock - free)} t booked at the source. " +
            "Remove an unstarted booking, use the unbooked amount or wait for the transfer.",
            new BookingScope(resources, IncludeDestination: false, SourceOutgoing: true));

    private static void RequireDirectMode(Request request)
    {
        if (request.Mode != "Direct")
            throw new InvalidOperationException("Use a direct stock move.");
    }

    private static string Tons(long kilograms) => (kilograms / 1000m).ToString("0.###", CultureInfo.InvariantCulture);

    private bool HasUnsettledRequest(Entity actor) =>
        EntityManager.HasComponent<ResourceBuyer>(actor) || EntityManager.HasComponent<ResourceExporter>(actor) ||
        EntityManager.HasComponent<StorageTransfer>(actor) || EntityManager.HasComponent<PathInformation>(actor);

    private static Endpoint Describe((Entity Property, Entity Actor, Entity Prefab, Resource Supports, int Capacity) endpoint,
        Resources[] stock) => new(Id(endpoint.Property), Id(endpoint.Actor), Id(endpoint.Prefab), endpoint.Capacity,
            endpoint.Supports, stock.Select(row => row.m_Resource).ToArray(), stock.Select(row => row.m_Amount).ToArray());

    private static Booking[] BookingRows(StorageTransferRequest[] rows) => rows
        .Select(row => new Booking(Id(row.m_Target), row.m_Resource.ToString(), row.m_Amount, (int)row.m_Flags)).ToArray();

    private void Apply(string value)
    {
        var preview = pending;
        string expectedToken = token;
        pending = null;
        token = "";
        if (preview == null || value != expectedToken)
            throw new InvalidOperationException("Open a new preview first.");
        var current = Build(preview.Request);
        if (JsonConvert.SerializeObject(preview, Json) != JsonConvert.SerializeObject(current.Plan, Json))
            throw new InvalidOperationException("The city, stock or bookings changed. Review the operation again.");

        if (preview.Operation == Operation.Release)
        {
            ApplyBooking(current);
            if (preview.Request.SelectedBooking != null)
                RefreshAfterBookingRelease();
        }
        else
            ApplyStock(current);
        message = preview.Operation == Operation.Release
            ? $"Released {preview.ReleaseKg / 1000m:0.###} t. Incoming booking retained {preview.RetainedKg / 1000m:0.###} t."
            : $"{(preview.Operation == Operation.Empty ? "Removed" : "Moved")} {preview.Changes.Sum(row => (long)row.Amount) / 1000m:0.###} t.";
    }

    private void ApplyStock(Prepared plan)
    {
        var from = plan.SourceStock.ToArray();
        var to = plan.DestinationStock.ToList();
        foreach (var change in plan.Plan.Changes)
        {
            int sourceIndex = Array.FindIndex(from, row => row.m_Resource == change.Resource);
            from[sourceIndex].m_Amount = checked(from[sourceIndex].m_Amount - change.Amount);
            if (plan.To == Entity.Null)
                continue;
            int destinationIndex = to.FindIndex(row => row.m_Resource == change.Resource);
            var existing = destinationIndex < 0 ? new Resources { m_Resource = change.Resource } : to[destinationIndex];
            existing.m_Amount = checked(existing.m_Amount + change.Amount);
            if (destinationIndex < 0)
                to.Add(existing);
            else
                to[destinationIndex] = existing;
        }

        var sourceBuffer = EntityManager.GetBuffer<Resources>(plan.From);
        sourceBuffer.EnsureCapacity(from.Length);
        DynamicBuffer<Resources> destinationBuffer = default;
        if (plan.To != Entity.Null)
        {
            destinationBuffer = EntityManager.GetBuffer<Resources>(plan.To);
            destinationBuffer.EnsureCapacity(to.Count);
        }

        Commit(plan.Plan, () =>
        {
            WriteBuffer(sourceBuffer, from);
            if (plan.To != Entity.Null)
                WriteBuffer(destinationBuffer, to);
        }, () =>
        {
            WriteBuffer(sourceBuffer, plan.SourceStock);
            if (plan.To != Entity.Null)
                WriteBuffer(destinationBuffer, plan.DestinationStock);
        });
    }

    private void ApplyBooking(Prepared plan)
    {
        var from = plan.SourceBookingRows.ToList();
        var to = plan.DestinationBookingRows.ToList();
        from.RemoveAt(plan.OutgoingIndex);
        var retained = to[plan.IncomingIndex];
        retained.m_Amount = plan.Plan.RetainedKg;
        if (retained.m_Amount == 0)
            to.RemoveAt(plan.IncomingIndex);
        else
            to[plan.IncomingIndex] = retained;
        var sourceBuffer = EntityManager.GetBuffer<StorageTransferRequest>(plan.From);
        var destinationBuffer = EntityManager.GetBuffer<StorageTransferRequest>(plan.To);
        Commit(plan.Plan, () =>
        {
            WriteBuffer(sourceBuffer, from);
            WriteBuffer(destinationBuffer, to);
        }, () =>
        {
            WriteBuffer(sourceBuffer, plan.SourceBookingRows);
            WriteBuffer(destinationBuffer, plan.DestinationBookingRows);
        });
    }

    private static void WriteBuffer<T>(DynamicBuffer<T> buffer, System.Collections.Generic.IReadOnlyList<T> rows) where T : unmanaged
    {
        buffer.ResizeUninitialized(rows.Count);
        for (int i = 0; i < rows.Count; i++)
            buffer[i] = rows[i];
        for (int i = 0; i < rows.Count; i++)
            if (!buffer[i].Equals(rows[i]))
                throw new InvalidOperationException("The changed buffer could not be verified.");
    }

    private static void Commit(Plan plan, Action mutate, Action rollback)
        => CommitWithReceipt(plan, $"operation={plan.Operation} source={plan.From.Actor} destination={plan.To?.Actor}",
            "both buffers", mutate, rollback);

    private static void CommitWithReceipt(object plan, string description, string buffers, Action mutate, Action rollback)
    {
        string folder = Path.Combine(UnityEngine.Application.persistentDataPath, "ModsData", "MSAStockTools", "Receipts");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.jsonl");
        File.WriteAllText(path, JsonConvert.SerializeObject(new { state = "PREPARED", plan }, Json) + "\n");
        try
        {
            mutate();
        }
        catch (Exception error)
        {
            try
            {
                rollback();
                AppendReceipt(path, "ROLLED_BACK");
            }
            catch (Exception restoreError)
            {
                AppendReceipt(path, "ROLLBACK_FAILED");
                Mod.Log.Error(restoreError, "STOCK_TOOL_ROLLBACK_FAILED " + path);
                throw new InvalidOperationException($"The stock tool could not restore {buffers}. Reload the save before continuing.");
            }
            throw new InvalidOperationException($"The stock tool restored {buffers} after an error.", error);
        }
        AppendReceipt(path, "COMMITTED");
        Mod.Log.Info($"STOCK_TOOL_COMMITTED {description} receipt={path}");
    }

    private static void AppendReceipt(string path, string value)
    {
        try { File.AppendAllText(path, JsonConvert.SerializeObject(new { state = value }) + "\n"); }
        catch (Exception error) { Mod.Log.Warn("STOCK_TOOL_RECEIPT " + error.Message); }
    }

    private void Publish()
    {
        if (state == null)
            return;
        state.Update(JsonConvert.SerializeObject(new
        {
            version = Mod.Version,
            source = Label(source),
            sourceId = Live(source) ? Id(source) : "",
            destination = Label(destination),
            pickingDestination = destinationPicker.Active,
            message,
            directGoods,
            emptyGoods,
            releaseGoods,
            bookingGoods,
            bookingResource,
            bookingReady = bookingScope != null,
            bookingBlocked = bookingScope?.Blocked ?? false,
            bookingRows = bookingRows.Select(row => new
            {
                row.Id,
                direction = row.Incoming ? "IN" : "OUT",
                endpoint = row.AtDestination ? "Destination" : "Source",
                resource = row.Resource.ToString(),
                row.Terminal,
                row.Amount,
                row.Status,
                canRemove = row.Status.Length == 0
            }),
            token,
            preview = pending == null ? null : new
            {
                operation = (int)pending.Operation,
                bookingId = pending.Request.SelectedBooking?.Id,
                rows = pending.Changes.Select(row => new { resource = row.Resource.ToString(), row.Amount, row.Protected }),
                pending.ReleaseKg,
                pending.RetainedKg
            }
        }, Json));
    }

    private string Label(Entity entity) => Live(entity) ? names.GetRenderedLabelName(entity) ?? Id(entity) : "";
    private static string Id(Entity entity) => $"{entity.Index}:{entity.Version}";
}
