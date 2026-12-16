using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Purpose = Colossal.Serialization.Entities.Purpose;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Objects;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace Cargo3.Briar;

/// <summary>Validates new commercial commitments immediately before the game's consumer jobs.</summary>
internal static class NativeBookingAcceptance
{
    private static readonly ConditionalWeakTable<World, BookingBudget> Budgets = new();
    private static BookingBudget candidateBudget;

    internal static void Register(UpdateSystem updateSystem)
    {
        updateSystem.UpdateBefore<BookingBuyerBefore, ResourceBuyerSystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateAfter<BookingBuyerAfter, ResourceBuyerSystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateBefore<BookingExporterBefore, ResourceExporterSystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateAfter<BookingExporterAfter, ResourceExporterSystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateBefore<BookingStorageBefore, StorageTransferSystem>(SystemUpdatePhase.GameSimulation);
        updateSystem.UpdateAfter<BookingStorageAfter, StorageTransferSystem>(SystemUpdatePhase.GameSimulation);
    }

    internal static BookingBudget For(World world)
    {
        var budget = Budgets.GetValue(world, w => new BookingBudget(w));
        candidateBudget = budget;
        return budget;
    }

    internal static bool CanCandidateTrade(EntityManager manager, Entity requester, Entity partner,
        Resource goods, int amount, bool requesterBuys)
    {
        if (candidateBudget == null || !candidateBudget.Manager.Equals(manager))
            return true;
        Entity seller = requesterBuys ? partner : requester;
        Entity buyer = requesterBuys ? requester : partner;
        var decision = candidateBudget.Limit(seller, buyer, goods, amount, stage: false, requesterBuys, out _);
        return decision != 0;
    }

    internal static void Reset(World world)
    {
        if (Budgets.TryGetValue(world, out var budget))
            budget.Reset();
    }
}

public static class NativeBookingTrace
{
    public static Action<uint, Entity, Entity, Resource, int, int, string, string> Acceptance { get; set; }
    public static Func<uint, Entity, Entity, Entity, string, bool> CottonCheckout { get; set; }

    internal static bool ObservesCotton(Resource goods) => CottonCheckout != null && goods == Resource.Cotton;

    internal static void Report(uint frame, Entity seller, Entity buyer, Resource goods, int requested,
        int allowed, string source, string reason)
    {
        if (Acceptance is not { } observe)
            return;
        try { observe(frame, seller, buyer, goods, requested, allowed, source, reason); }
        catch (Exception error)
        {
            Acceptance = null;
            Mod.Log.Warn($"Cargo 3 disabled booking measurement: {error.Message}");
        }
    }

    internal static void ReportCotton(EntityManager manager, uint frame, BookingConsumer kind, Entity carrier,
        PathInformation path, Entity seller, Entity buyer, int requested, int allowed, bool tradeRules,
        string source, string outcome, bool nativeCheckout)
    {
        var observe = CottonCheckout;
        if (observe == null)
            return;
        try
        {
            var sellerProperty = BriarRuntime.Property(seller);
            var buyerProperty = BriarRuntime.Property(buyer);
            var buy = tradeRules ? BriarRuntime.CandidateRule(buyerProperty, Resource.Cotton, true) : null;
            var sell = tradeRules ? BriarRuntime.CandidateRule(sellerProperty, Resource.Cotton, false) : null;
            int buyerRank = buy?.Rank(seller, sellerProperty, waiting: false) ?? 0;
            int sellerRank = sell?.Rank(buyer, buyerProperty, waiting: false) ?? 0;
            string legs = CottonLegs(manager, carrier, path, kind, allowed, nativeCheckout, out var routeStatus);
            string allowedKg = allowed >= 0 ? allowed.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
            string details = FormattableString.Invariant(
                $"{Identify(sellerProperty)};{Identify(buyerProperty)};{Identify(path.m_Origin)};{Identify(path.m_Destination)};Cotton;{requested};{allowedKg};{source};{outcome};{path.m_State};{BriarRuntime.PolicyRevision};{buy?.PolicyMode ?? -1};{buyerRank};{sell?.PolicyMode ?? -1};{sellerRank};{routeStatus};{legs}");
            if (!observe(frame, carrier, seller, buyer, details))
                CottonCheckout = null;
        }
        catch (Exception error)
        {
            CottonCheckout = null;
            Mod.Log.Warn($"Cargo 3 disabled Cotton checkout measurement: {error.Message}");
        }
    }

    private static string CottonLegs(EntityManager manager, Entity carrier, PathInformation path,
        BookingConsumer kind, int allowed, bool nativeCheckout, out string status)
    {
        status = "not_read";
        if (!nativeCheckout || allowed <= 0 || kind != BookingConsumer.Storage)
            return "";
        if (!manager.HasBuffer<PathElement>(carrier))
        {
            status = "missing_native_path";
            return "";
        }
        var elements = manager.GetBuffer<PathElement>(carrier, true);
        if (elements.Length > 4096)
        {
            status = "path_detail_limit";
            return "";
        }
        var legs = new List<NativeFreeStorageRules.Leg<Entity>>();
        if (!NativeFreeStoragePath.TryReadLegs(manager, path, elements, legs, out var reason))
        {
            status = reason;
            return "";
        }
        if (legs.Count > 32)
        {
            status = "leg_detail_limit";
            return "";
        }
        var entries = new string[legs.Count];
        for (int i = 0; i < entries.Length; i++)
            entries[i] = FormattableString.Invariant($"{Identify(legs[i].From)}>{Identify(legs[i].To)}:{(StorageTransferFlags)legs[i].Flags}");
        status = "decoded_native_legs";
        return string.Join("|", entries);
    }

    private static string Identify(Entity entity) => entity == Entity.Null ? "" :
        FormattableString.Invariant($"{entity.Index}:{entity.Version}");
}

internal enum BookingConsumer : byte { Buyer, Exporter, Storage }

public abstract partial class BookingBeforeConsumer : GameSystemBase
{
    private readonly List<Change> restore = new();
    private EntityQuery requests;
    private bool verified, faulted, waitEvidenceFaulted;
    private GameSystemBase consumer;
    private SimulationSystem simulation;
    private BookingBudget budget;
    private NativeFreeStorageTrial freeStorage;
    private NativeTradeGate tradeGate;
    private NativeStorageWaitCheckout storageWaits;
    private NativeCompanyWaitCheckout companyWaits;
    private StoragePairedCheckout pairedStorage;
    private NativeStockRefill stockRefill;

    private readonly struct Change
    {
        internal readonly Entity Carrier, Actor, Seller, Buyer;
        internal readonly Resource Goods;
        internal readonly int Original, Limited;
        internal readonly PathInformation Path;

        internal Change(Entity carrier, Entity actor, Entity seller, Entity buyer, Resource goods,
            int original, int limited, PathInformation path) =>
            (Carrier, Actor, Seller, Buyer, Goods, Original, Limited, Path) = (carrier, actor, seller, buyer, goods,
                original, limited, path);
    }

    private protected abstract BookingConsumer Kind { get; }
    private protected abstract GameSystemBase Consumer { get; }
    private protected virtual bool CanAuthorize => true;
    private protected virtual bool HasIndependentImportPolicy => false;
    private protected virtual bool BlocksExternalPurchase(Entity buyer, Entity seller, Resource goods, int quantity) => false;

    protected override void OnCreate()
    {
        base.OnCreate();
        verified = NativeTradeGate.Verified;
        consumer = Consumer;
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
        var kind = Kind;
        var components = kind switch
        {
            BookingConsumer.Buyer => ComponentType.ReadWrite<ResourceBuyer>(),
            BookingConsumer.Exporter => ComponentType.ReadWrite<ResourceExporter>(),
            _ => ComponentType.ReadWrite<StorageTransfer>()
        };
        requests = GetEntityQuery(new EntityQueryDesc
        {
            All = new[] { ComponentType.ReadWrite<PathInformation>(), components },
            None = new[] { ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<Deleted>(),
                ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Temp>() }
        });
        budget = NativeBookingAcceptance.For(World);
        if (kind == BookingConsumer.Storage)
        {
            freeStorage = new NativeFreeStorageTrial(World, budget);
            storageWaits = new NativeStorageWaitCheckout();
            pairedStorage = new StoragePairedCheckout(EntityManager, (StorageTransferSystem)consumer);
        }
        else
            companyWaits = new NativeCompanyWaitCheckout();
        tradeGate = World.GetExistingSystemManaged<NativeTradeGate>();
    }

    public override int GetUpdateInterval(SystemUpdatePhase phase) => (consumer ?? Consumer).GetUpdateInterval(phase);
    public override int GetUpdateOffset(SystemUpdatePhase phase) => (consumer ?? Consumer).GetUpdateOffset(phase);

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        restore.Clear();
        storageWaits?.Clear();
        companyWaits?.Clear();
        pairedStorage?.Reset();
        faulted = waitEvidenceFaulted = false;
        NativeBookingAcceptance.Reset(World);
        freeStorage?.Arm();
        base.OnGamePreload(purpose, mode);
    }

    protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
    {
        base.OnGameLoadingComplete(purpose, mode);
        if (mode == GameMode.Game)
        {
            freeStorage?.Validate();
            if (pairedStorage != null)
                NativeStoragePairHook.Install();
        }
    }

    protected override void OnUpdate()
    {
        if (!verified || faulted || !consumer.Enabled || !CanAuthorize ||
            !HasIndependentImportPolicy && (!BriarRuntime.IsReady ||
                !(DiagnosticStages.TradeGateEnabled && BriarRuntime.HasTradeWork) && !BriarRuntime.MinimumOrderEnabled) ||
            requests.IsEmptyIgnoreFilter)
            return;
        long started = NativeEngineTiming.Begin();
        try
        {
            Apply();
        }
        catch (Exception error)
        {
            faulted = true;
            storageWaits?.Clear();
            companyWaits?.Clear();
            pairedStorage?.Clear();
            Mod.Log.Error($"Cargo 3 booking acceptance {Kind} stopped for this load: {error}");
            Restore();
        }
        finally
        {
            NativeEngineTiming.RecordAuthorization(started);
        }
    }

    private void Apply()
    {
        tradeGate ??= World.GetExistingSystemManaged<NativeTradeGate>();
        storageWaits?.Clear();
        companyWaits?.Clear();
        pairedStorage?.Clear();
        bool tradeRules = DiagnosticStages.TradeGateEnabled && BriarRuntime.HasTradeWork;
        bool minimumOrder = BriarRuntime.MinimumOrderEnabled;
        int storageOrderMaximum = Kind == BookingConsumer.Storage && DiagnosticStages.SavedStockOrdersEnabled
            ? UiRegistration.Options?.MaximumStorageOrderKg ?? 0 : 0;
        bool watchWaits = tradeRules && !waitEvidenceFaulted && tradeGate?.HasCheckoutWork == true;
        using var actors = requests.ToEntityArray(Allocator.Temp);
        var manager = EntityManager;
        foreach (var carrier in actors)
        {
            var path = manager.GetComponentData<PathInformation>(carrier);
            if (tradeRules && (path.m_State & PathFlags.Pending) == 0 &&
                Read(carrier, out _, out var exhaustedGoods, out var amount) && BriarRuntime.ManagesTradeResource(exhaustedGoods))
            {
                var endpoint = Kind == BookingConsumer.Storage && amount < 0 ? path.m_Origin : path.m_Destination;
                if (endpoint == Entity.Null && tradeGate?.HoldExhaustedOrder(carrier, exhaustedGoods) == true)
                    continue;
            }

            // MSA Import/Export may already have rejected this path. Its fields stay untouched.
            if ((path.m_State & (PathFlags.Pending | PathFlags.Failed | PathFlags.Obsolete | PathFlags.CachedObsolete)) != 0)
            {
                if (NativeBookingTrace.CottonCheckout != null && Kind == BookingConsumer.Storage &&
                    (path.m_State & PathFlags.Pending) == 0 && path.m_Origin != Entity.Null &&
                    path.m_Destination != Entity.Null && Read(carrier, out _, out var skippedGoods, out var skippedKg) &&
                    NativeBookingTrace.ObservesCotton(skippedGoods))
                    ObserveCotton(carrier, path, path.m_Origin, path.m_Destination, Magnitude(skippedKg), -1,
                        "native_path_skipped", tradeRules);
                // Vanilla waits only on Pending. An obsolete named storage
                // result can still write a leg, so it is a competing route.
                if (watchWaits && !waitEvidenceFaulted && storageWaits != null &&
                    (path.m_State & PathFlags.Pending) == 0 && path.m_Origin != Entity.Null &&
                    path.m_Destination != Entity.Null && path.m_Origin != path.m_Destination &&
                    Read(carrier, out _, out var otherGoods, out int otherAmount) && BriarRuntime.ManagesTradeResource(otherGoods))
                    storageWaits.Add(carrier, path, otherGoods, otherAmount, watched: false);
                continue;
            }
            if (!Read(carrier, out var actor, out var goods, out int original))
                continue;
            bool buying = Kind == BookingConsumer.Buyer || Kind == BookingConsumer.Storage && original < 0;
            Entity partner = Kind == BookingConsumer.Storage && buying ? path.m_Origin : path.m_Destination;
            if (partner == Entity.Null || partner == actor || !manager.Exists(partner))
                continue;
            Entity seller = buying ? partner : actor;
            Entity buyer = buying ? actor : partner;
            int quantity = (int)Math.Min(int.MaxValue, Math.Abs((long)original));
            if (Kind == BookingConsumer.Buyer && BlocksExternalPurchase(buyer, seller, goods, quantity))
            {
                Observe(carrier, path, seller, buyer, goods, quantity, 0, "matched_external_rule", tradeRules);
                RejectOrContinue(manager, carrier, partner, goods, path);
                continue;
            }
            if (!BriarRuntime.ManagesTradeResource(goods) || !tradeRules && !minimumOrder)
                continue;
            int originalRequest = original;
            int partialLimit = tradeRules && Kind == BookingConsumer.Storage
                ? tradeGate?.TakePartialStorageLimit(actor, partner, goods, original, out originalRequest) ?? 0 : 0;
            int requestedQuantity = (int)Math.Min(int.MaxValue, Math.Abs((long)originalRequest));
            if (tradeRules && tradeGate?.BlocksBooking(carrier, seller, buyer, goods) == true)
            {
                Observe(carrier, path, seller, buyer, goods, requestedQuantity, 0, "endpoint_order_pending", tradeRules);
                RejectOrContinue(manager, carrier, partner, goods, path);
                continue;
            }
            if (tradeRules && RejectsPair(seller, buyer, goods))
            {
                Observe(carrier, path, seller, buyer, goods, requestedQuantity, 0, "matched_endpoint_rule", tradeRules);
                RejectOrContinue(manager, carrier, partner, goods, path);
                continue;
            }

            bool isFreeStorageTrial = tradeRules && freeStorage?.Applies(seller, buyer) == true;
            if (isFreeStorageTrial && original == int.MinValue)
            {
                Observe(carrier, path, seller, buyer, goods, quantity, 0, "free_storage_invalid_amount", tradeRules);
                RejectOrContinue(manager, carrier, partner, goods, path);
                continue;
            }
            bool companyPartial = tradeRules && Kind == BookingConsumer.Buyer &&
                tradeGate?.UsesCompanyPartial(carrier, goods) == true;
            if (!companyPartial && tradeRules && Kind == BookingConsumer.Buyer &&
                CanRevalidatePartialPurchase(manager, carrier, seller, buyer, goods, quantity))
            {
                // A save preserves the game's ranked result and the original
                // request. Rebuild the authorization from live stock and policy.
                tradeGate?.TrackResolvedCompanyPartial(carrier, buyer, goods, original);
                companyPartial = true;
            }
            // Normal submissions already fit the stock planner's ceiling. Reuse
            // this checkout for owned searches that predate a lower setting.
            bool cappedOwnedStock = storageOrderMaximum > 0 && quantity > storageOrderMaximum &&
                (tradeGate?.OwnsStorageOrder(carrier, goods, originalRequest) == true ||
                    (stockRefill ??= World.GetExistingSystemManaged<NativeStockRefill>())?
                        .OwnsCheckoutRequest(carrier, goods, originalRequest, simulation.frameIndex) == true);
            if (cappedOwnedStock)
                quantity = storageOrderMaximum;
            int allowed = budget.Limit(seller, buyer, goods, quantity,
                stage: true, buying, out bool volumeChecked,
                requirePhysicalBudget: isFreeStorageTrial || partialLimit > 0 || companyPartial || cappedOwnedStock,
                usePolicyVolume: tradeRules, requireBuyerCapacity: companyPartial, keepStorageCapacity: isFreeStorageTrial);
            if (allowed == 0)
            {
                Observe(carrier, path, seller, buyer, goods, requestedQuantity, 0, "volume_unavailable", tradeRules);
                RejectOrContinue(manager, carrier, partner, goods, path);
                continue;
            }
            if (isFreeStorageTrial)
            {
                ApplyFreeStorage(carrier, seller, buyer, goods, original, requestedQuantity, allowed, path);
                continue;
            }
            if (volumeChecked && Kind != BookingConsumer.Storage)
                budget.WatchTrips(carrier);
            if (volumeChecked)
                Observe(carrier, path, seller, buyer, goods, requestedQuantity, allowed,
                    allowed < requestedQuantity ? "volume_limited" : "eligible_native_amount", tradeRules);
            else if (NativeBookingTrace.ObservesCotton(goods))
                ObserveCotton(carrier, path, seller, buyer, requestedQuantity, allowed, "volume_unchecked", tradeRules);
            int signed = original < 0 ? -allowed : allowed;
            if (volumeChecked)
                restore.Add(new Change(carrier, actor, seller, buyer, goods, original, signed, path));
            if (tradeRules && pairedStorage != null && NativeStoragePairHook.Ready && budget.IsPhysical(goods))
            {
                bool tracked = tradeGate?.IsTrackedOrder(carrier, goods) == true;
                uint requestFrame = 0;
                // Tracking is sufficient for the repair. Ask the scheduler for the
                // original request key as well when the separate meter is attached.
                bool owned = (!tracked || NativeStorageTransactionTrace.Observe != null) &&
                    (stockRefill ??= World.GetExistingSystemManaged<NativeStockRefill>())?
                        .TryGetOwnedPathRequestFrame(carrier, goods, original, simulation.frameIndex, out requestFrame) == true;
                if (tracked || owned || BriarRuntime.CandidateRule(BriarRuntime.Property(seller), goods, false)?.HasControl == true ||
                    BriarRuntime.CandidateRule(BriarRuntime.Property(buyer), goods, true)?.HasControl == true ||
                    BriarRuntime.VolumeRule(BriarRuntime.Property(seller), goods) != null ||
                    BriarRuntime.VolumeRule(BriarRuntime.Property(buyer), goods) != null)
                    pairedStorage.Track(carrier, path, goods, signed, original, requestFrame);
            }
            if (signed != original)
                SetAmount(manager, carrier, signed);
            if ((watchWaits || companyPartial) && tradeGate != null && !waitEvidenceFaulted)
                WatchWait(manager, carrier, path, seller, buyer, partner, goods, signed);
        }
        if (watchWaits && !waitEvidenceFaulted && storageWaits != null)
        {
            try { storageWaits.Capture(manager, simulation.frameIndex, BriarRuntime.PolicyRevision); }
            catch (Exception error) { DisableWaitEvidence(error); }
        }
        pairedStorage?.Arm(simulation.frameIndex);
    }

    private bool CanRevalidatePartialPurchase(EntityManager manager, Entity carrier, Entity seller, Entity buyer,
        Resource goods, int quantity)
    {
        if (quantity <= 1 || manager.HasComponent<Game.Objects.OutsideConnection>(seller) ||
            !manager.HasComponent<PropertyRenter>(seller) ||
            !manager.HasComponent<BuyingCompany>(buyer) || !manager.HasBuffer<TripNeeded>(carrier) ||
            !manager.HasBuffer<Resources>(seller) || !budget.IsPhysical(goods))
            return false;
        var buyerProperty = BriarRuntime.Property(buyer);
        if (BriarRuntime.CandidateRule(buyerProperty, goods, buy: true)?.HasControl != true &&
            BriarRuntime.VolumeRule(buyerProperty, goods) == null && BriarRuntime.StockMinimumOrder(buyerProperty, goods) <= 0)
            return false;
        // The native setup and checkout reject a local seller below half the
        // request. Only revalidate there, leaving normal checkouts unchanged.
        int stock = EconomyUtils.GetResources(goods, manager.GetBuffer<Resources>(seller, true));
        return stock > 0 && stock < quantity / 2;
    }

    private void WatchWait(EntityManager manager, Entity carrier, PathInformation path, Entity seller,
        Entity buyer, Entity partner, Resource goods, int signed)
    {
        try
        {
            bool tracked = tradeGate.IsTrackedOrder(carrier, goods);
            bool watched = tracked || tradeGate.HasTradeWait(seller, buyer, goods);
            if (tracked)
                tradeGate.WatchOrderCommit(carrier, partner, goods);
            if (storageWaits != null)
                storageWaits.Add(carrier, path, goods, signed, watched);
            else if (watched)
                companyWaits.Capture(manager, carrier, seller, buyer, goods, Kind == BookingConsumer.Buyer,
                    Math.Abs(signed), simulation.frameIndex, BriarRuntime.PolicyRevision);
        }
        catch (Exception error) { DisableWaitEvidence(error); }
    }

    private void RejectOrContinue(EntityManager manager, Entity carrier, Entity partner, Resource goods,
        PathInformation path)
    {
        if (!DiagnosticStages.TradeGateEnabled || tradeGate?.ContinueRejectedOrder(carrier, partner, goods) != true)
        {
            tradeGate?.AbortRejectedOrder(carrier, goods);
            Reject(manager, carrier, path);
        }
    }

    private void DisableWaitEvidence(Exception error)
    {
        waitEvidenceFaulted = true;
        storageWaits?.Clear();
        companyWaits?.Clear();
        Mod.Log.Warn($"Cargo 3 wait reset observation {Kind} stopped for this load: {error}");
    }

    private void ApplyFreeStorage(Entity carrier, Entity seller, Entity buyer, Resource goods, int original,
        int quantity, int amount, PathInformation path)
    {
        bool success;
        string reason;
        NativeFreeStoragePath.Plan plan;
        try
        {
            success = freeStorage.TryCommit(carrier, seller, buyer, goods, original, amount, path, out plan, out reason);
        }
        catch
        {
            budget.Release(seller, buyer, goods, amount);
            var manager = EntityManager;
            if (manager.Exists(carrier) && manager.HasComponent<StorageTransfer>(carrier) &&
                manager.HasComponent<PathInformation>(carrier))
                Reject(manager, carrier, path);
            throw;
        }

        if (success)
        {
            tradeGate?.WatchOrderCommit(carrier, original < 0 ? seller : buyer, goods);
            tradeGate?.ObserveOrderCommit(carrier, seller, buyer, goods, amount);
            freeStorage.RecordCommit(plan);
        }
        else
        {
            budget.Release(seller, buyer, goods, amount);
            Reject(EntityManager, carrier, path);
        }
        Observe(carrier, path, seller, buyer, goods, quantity, success ? amount : 0, reason,
            tradeRules: true, nativeCheckout: false);
    }

    private static int Magnitude(int amount) => (int)Math.Min(int.MaxValue, Math.Abs((long)amount));

    private string BookingSource => Kind == BookingConsumer.Buyer ? "buyer" :
        Kind == BookingConsumer.Exporter ? "exporter" : "storage";

    private void Observe(Entity carrier, PathInformation path, Entity seller, Entity buyer, Resource goods,
        int requested, int allowed, string reason, bool tradeRules, bool nativeCheckout = true)
    {
        if (NativeBookingTrace.Acceptance != null)
            NativeBookingTrace.Report(simulation.frameIndex, seller, buyer, goods, requested, allowed,
                BookingSource, reason);
        if (NativeBookingTrace.ObservesCotton(goods))
            ObserveCotton(carrier, path, seller, buyer, requested, allowed, reason, tradeRules, nativeCheckout);
    }

    private void ObserveCotton(Entity carrier, PathInformation path, Entity seller, Entity buyer, int requested,
        int allowed, string outcome, bool tradeRules, bool nativeCheckout = true) =>
        NativeBookingTrace.ReportCotton(EntityManager, simulation.frameIndex, Kind, carrier, path, seller, buyer,
            requested, allowed, tradeRules, BookingSource, outcome, nativeCheckout);

    private static bool RejectsPair(Entity seller, Entity buyer, Resource goods)
    {
        Entity sellerProperty = BriarRuntime.Property(seller);
        Entity buyerProperty = BriarRuntime.Property(buyer);
        var buy = BriarRuntime.CandidateRule(buyerProperty, goods, true);
        var sell = BriarRuntime.CandidateRule(sellerProperty, goods, false);
        return (buy != null && buy.Rank(seller, sellerProperty, waiting: false) < 0) ||
               (sell != null && sell.Rank(buyer, buyerProperty, waiting: false) < 0);
    }

    private static void Reject(EntityManager manager, Entity carrier, PathInformation path)
    {
        // Native consumers reliably reject null endpoints and clean up the attempted path.
        path.m_Origin = Entity.Null;
        path.m_Destination = Entity.Null;
        path.m_Distance = 0;
        path.m_State |= PathFlags.Failed;
        manager.SetComponentData(carrier, path);
    }

    private bool Read(Entity carrier, out Entity actor, out Resource goods, out int amount)
    {
        var manager = EntityManager;
        actor = carrier;
        switch (Kind)
        {
            case BookingConsumer.Buyer:
                var buy = manager.GetComponentData<ResourceBuyer>(carrier);
                if (buy.m_Payer != Entity.Null)
                    actor = buy.m_Payer;
                goods = buy.m_ResourceNeeded;
                amount = buy.m_AmountNeeded;
                break;
            case BookingConsumer.Exporter:
                var sell = manager.GetComponentData<ResourceExporter>(carrier);
                goods = sell.m_Resource;
                amount = sell.m_Amount;
                break;
            default:
                var move = manager.GetComponentData<StorageTransfer>(carrier);
                goods = move.m_Resource;
                amount = move.m_Amount;
                break;
        }
        return goods != Resource.NoResource && amount != 0 && manager.Exists(actor) &&
            !manager.HasComponent<Citizen>(actor) && !manager.HasComponent<Household>(actor);
    }

    private void SetAmount(EntityManager manager, Entity carrier, int amount)
    {
        switch (Kind)
        {
            case BookingConsumer.Buyer:
                var buyer = manager.GetComponentData<ResourceBuyer>(carrier);
                buyer.m_AmountNeeded = amount;
                manager.SetComponentData(carrier, buyer);
                break;
            case BookingConsumer.Exporter:
                var seller = manager.GetComponentData<ResourceExporter>(carrier);
                seller.m_Amount = amount;
                manager.SetComponentData(carrier, seller);
                break;
            default:
                var transfer = manager.GetComponentData<StorageTransfer>(carrier);
                transfer.m_Amount = amount;
                manager.SetComponentData(carrier, transfer);
                break;
        }
    }

    internal bool HasPendingCheckout => restore.Count != 0 || pairedStorage?.Pending == true || storageWaits?.HasPending == true ||
        companyWaits?.HasPending == true;

    internal void FinishCheckout()
    {
        try
        {
            pairedStorage?.Complete(simulation.frameIndex);
            if (storageWaits?.HasPending == true)
                storageWaits.Confirm(EntityManager, simulation.frameIndex, BriarRuntime.PolicyRevision,
                    tradeGate.ObserveOrderCommit);
            if (companyWaits?.HasPending == true)
                companyWaits.Confirm(EntityManager, simulation.frameIndex, BriarRuntime.PolicyRevision,
                    tradeGate.ObserveOrderCommit);
        }
        catch (Exception error) { DisableWaitEvidence(error); }
        finally { Restore(); }
    }

    internal void Restore()
    {
        if (restore.Count == 0)
            return;
        var manager = EntityManager;
        foreach (var saved in restore)
        {
            if (!manager.Exists(saved.Carrier) || !manager.HasComponent(saved.Carrier, RequestComponent) ||
                !manager.HasComponent<PathInformation>(saved.Carrier) ||
                !Read(saved.Carrier, out var actor, out var goods, out int amount) ||
                actor != saved.Actor || goods != saved.Goods || amount != saved.Limited)
                continue;
            var current = manager.GetComponentData<PathInformation>(saved.Carrier);
            bool blocked = (current.m_State & PathFlags.Failed) != 0 && current.m_Origin == Entity.Null &&
                current.m_Destination == Entity.Null;
            bool samePath = current.m_Origin == saved.Path.m_Origin && current.m_Destination == saved.Path.m_Destination &&
                current.m_State == saved.Path.m_State && current.m_Distance == saved.Path.m_Distance;
            if (blocked)
                budget.Release(saved.Seller, saved.Buyer, saved.Goods, (int)Math.Abs((long)saved.Limited));
            if ((blocked || samePath) && saved.Limited != saved.Original)
                SetAmount(manager, saved.Carrier, saved.Original);
        }
        restore.Clear();
    }

    private ComponentType RequestComponent => Kind switch
    {
        BookingConsumer.Buyer => ComponentType.ReadOnly<ResourceBuyer>(),
        BookingConsumer.Exporter => ComponentType.ReadOnly<ResourceExporter>(),
        _ => ComponentType.ReadOnly<StorageTransfer>()
    };
}

public sealed partial class BookingBuyerBefore : BookingBeforeConsumer
{
    private BuyerCompatibility.Binding binding;

    private protected override BookingConsumer Kind => BookingConsumer.Buyer;
    private protected override GameSystemBase Consumer => World.GetOrCreateSystemManaged<ResourceBuyerSystem>();
    private protected override bool CanAuthorize => (binding ??= BuyerCompatibility.For(World)).CanAuthorizeVanilla;
}

public sealed partial class BookingExporterBefore : BookingBeforeConsumer
{
    private protected override BookingConsumer Kind => BookingConsumer.Exporter;
    private protected override GameSystemBase Consumer => World.GetOrCreateSystemManaged<ResourceExporterSystem>();
}

public sealed partial class BookingStorageBefore : BookingBeforeConsumer
{
    private protected override BookingConsumer Kind => BookingConsumer.Storage;
    private protected override GameSystemBase Consumer => World.GetOrCreateSystemManaged<StorageTransferSystem>();
}

public abstract partial class BookingAfterConsumer<TBefore> : GameSystemBase where TBefore : BookingBeforeConsumer
{
    private TBefore before;
    protected override void OnCreate()
    {
        base.OnCreate();
        before = World.GetOrCreateSystemManaged<TBefore>();
    }
    public override int GetUpdateInterval(SystemUpdatePhase phase) =>
        (before ?? World.GetOrCreateSystemManaged<TBefore>()).GetUpdateInterval(phase);
    public override int GetUpdateOffset(SystemUpdatePhase phase) =>
        (before ?? World.GetOrCreateSystemManaged<TBefore>()).GetUpdateOffset(phase);
    protected override void OnUpdate()
    {
        if (!before.HasPendingCheckout)
            return;
        long started = NativeEngineTiming.Begin();
        try { before.FinishCheckout(); }
        finally { NativeEngineTiming.RecordAuthorization(started); }
    }
}

public sealed partial class BookingBuyerAfter : BookingAfterConsumer<BookingBuyerBefore> {}
public sealed partial class BookingExporterAfter : BookingAfterConsumer<BookingExporterBefore> {}
public sealed partial class BookingStorageAfter : BookingAfterConsumer<BookingStorageBefore> {}
