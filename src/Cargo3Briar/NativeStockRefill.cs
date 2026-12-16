using System;
using System.Collections.Generic;
using System.Linq;
using Purpose = Colossal.Serialization.Entities.Purpose;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using CargoTransportStation = Game.Buildings.CargoTransportStation;
using StorageCompany = Game.Companies.StorageCompany;

namespace Cargo3.Briar;

public sealed partial class NativeStockRefill : GameSystemBase
{
    private const int UpdateInterval = 128;
    private readonly HashSet<(Entity Terminal, Resource Goods)> filling = new();
    private readonly Dictionary<(Entity Terminal, Resource Goods), Submission> lastRequest = new();
    private readonly Dictionary<(Entity Terminal, Resource Goods, bool Buying), StockRetrySchedule> retries = new();
    private readonly Dictionary<(Entity Terminal, Resource Goods, bool Buying), TradeCounterpartyPolicies> retryPolicies = new();
    private readonly HashSet<(Entity Terminal, Resource Goods, bool Buying)> reportedDeferrals = new();
    private readonly Dictionary<Entity, int> nextRule = new();
    private readonly List<(Entity Terminal, Resource Goods, Submission Request, int NextRule)> pending = new();
    private readonly HashSet<Entity> pendingActors = new();
    private readonly Dictionary<(Entity Property, string Role), List<StockPolicy>> policies = new();
    private readonly Dictionary<Resource, (long Incoming, long Outgoing)> commitments = new();
    private Dictionary<(Entity Actor, Resource Goods), StockPolicyInputs> policyInputs = new();
    private Dictionary<(Entity Actor, Resource Goods), StockPolicyInputs> previousPolicyInputs = new();
    private readonly Dictionary<(Entity Property, Entity Actor, Resource Goods), string> stockSkips = new();
    private (bool Enabled, StockOrderSource Mode, int MinOrder) cargoSettings, warehouseSettings;
    private bool tradeEnabled;
    private SimulationSystem simulation;
    private int policyRevision = -1;
    private int tradeSettingsRevision = -1;
    private int maximumOrderKg;
    private bool faulted;
    private bool syncTraced;
    private bool requestTraced;

    private struct Submission
    {
        internal uint Frame;
        internal (int SignedAmount, long Stock, long Incoming, long Outgoing) Inputs;
        internal (int SignedAmount, long Stock, long Incoming, long Outgoing) Estimate;
        internal bool Observed;
        internal int Amount => Inputs.SignedAmount;
    }

    private readonly struct StockPolicy
    {
        public readonly Resource Goods;
        public readonly StockOrderRule Levels;
        public readonly bool Buy;
        public readonly bool Sell;

        public StockPolicy(Resource goods, StockOrderRule levels, bool buy, bool sell)
        {
            Goods = goods;
            Levels = levels;
            Buy = buy;
            Sell = sell;
        }
    }

    private readonly record struct StockLevels(
        int Minimum, int Target, int Maximum, int SellStart, int Reserve, int MinBatch, int MaxBatch,
        bool IndependentFlow, bool BalancedFlow);

    private readonly record struct StockPolicyInputs(Entity Property, string Role, Entity District, StockLevels Levels,
        bool Buy, bool Sell, BriarRuntime.TradePolicyStamp BuyRule, BriarRuntime.TradePolicyStamp SellRule)
    {
        internal bool SameDirection(StockPolicyInputs previous, bool buying) =>
            Property == previous.Property && Role == previous.Role && District == previous.District && Levels == previous.Levels &&
            (buying ? Buy == previous.Buy && BuyRule.Equals(previous.BuyRule) :
                Sell == previous.Sell && SellRule.Equals(previous.SellRule));
    }

    protected override void OnCreate()
    {
        base.OnCreate();
        simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
    }

    protected override void OnGamePreload(Purpose purpose, GameMode mode)
    {
        filling.Clear();
        lastRequest.Clear();
        ClearRetryState();
        nextRule.Clear();
        pending.Clear();
        pendingActors.Clear();
        policies.Clear();
        policyInputs.Clear();
        previousPolicyInputs.Clear();
        stockSkips.Clear();
        policyRevision = -1;
        tradeSettingsRevision = -1;
        faulted = syncTraced = requestTraced = false;
        base.OnGamePreload(purpose, mode);
    }

    public override int GetUpdateInterval(SystemUpdatePhase phase) => UpdateInterval;

    internal bool OwnsPathRequest(Entity terminal, Resource goods, int signedAmount, uint frame) =>
        TryGetOwnedPathRequestFrame(terminal, goods, signedAmount, frame, out _);

    internal bool TryGetOwnedPathRequestFrame(Entity terminal, Resource goods, int signedAmount, uint frame, out uint requestFrame)
    {
        requestFrame = 0;
        var key = (terminal, goods);
        if (!TryFindSubmission(key, signedAmount, frame, out var request) || !RefreshPolicies() ||
            !lastRequest.ContainsKey(key) ||
            !EntityManager.HasComponent<StorageTransfer>(terminal))
            return false;
        var transfer = EntityManager.GetComponentData<StorageTransfer>(terminal);
        if (transfer.m_Resource != goods || transfer.m_Amount != signedAmount)
            return false;
        requestFrame = request.Frame;
        return true;
    }

    internal bool OwnsCheckoutRequest(Entity terminal, Resource goods, int signedAmount, uint frame) =>
        TryFindSubmission((terminal, goods), signedAmount, frame, out _);

    private bool TryFindSubmission((Entity Terminal, Resource Goods) key, int signedAmount, uint frame,
        out Submission request)
    {
        request = default;
        return signedAmount != 0 && DiagnosticStages.SavedStockOrdersEnabled && !faulted &&
            lastRequest.TryGetValue(key, out request) && request.Amount == signedAmount &&
            unchecked(frame - request.Frame) < StockRetrySchedule.InitialInterval;
    }

    internal void ObserveInitialPathSetup(Entity terminal, Resource goods, int signedAmount, uint frame,
        bool allCandidatesRejectedByPolicy, TradeCounterpartyPolicies counterparties = null)
    {
        // The gate calls only for its matched Cargo 3 StorageTransfer, before any
        // managed continuation. Repeated setup of the same submission counts once.
        var key = (terminal, goods);
        if (!lastRequest.TryGetValue(key, out var request) || !StockRetrySchedule.MatchesFirstSetup(
                frame, request.Frame, request.Amount, signedAmount, request.Observed))
            return;
        request.Observed = true;
        lastRequest[key] = request;
        var retryKey = (terminal, goods, signedAmount < 0);
        if (!allCandidatesRejectedByPolicy)
        {
            ResetRetry(terminal, goods, signedAmount < 0);
            return;
        }

        retries.TryGetValue(retryKey, out var previous);
        var schedule = previous.Reject(request.Frame, request.Inputs, request.Estimate);
        retries[retryKey] = schedule;
        if (counterparties == null)
            retryPolicies.Remove(retryKey);
        else
            retryPolicies[retryKey] = counterparties;
        ReportRetry(frame, terminal, goods, signedAmount, schedule.Due, "policy_rejected");
    }

    protected override void OnUpdate()
    {
        bool savedStockOrdersEnabled = DiagnosticStages.SavedStockOrdersEnabled;
        if (!savedStockOrdersEnabled || !DiagnosticStages.TradeGateEnabled)
            ClearRetryState();
        if (!savedStockOrdersEnabled || faulted || !PilotPolicies.IsReady || !NativeTradeGate.Verified)
            return;

        long started = NativeEngineTiming.Begin();
        try
        {
            RefillTerminals();
        }
        catch (Exception error)
        {
            faulted = true;
            DiagnosticStages.Mark("STOCK_REFILL_MANAGED_FAULT", $"{error.GetType().Name}: {error.Message}");
            Mod.Log.Error($"Cargo 3 stock refill stopped until the next load: {error}");
        }
        finally
        {
            NativeEngineTiming.RecordStock(started);
        }
    }

    private bool RefreshPolicies()
    {
        var options = UiRegistration.Options;
        if (options == null)
            return false;
        var cargoStock = options.StockFor("Cargo");
        var warehouseStock = options.StockFor("Warehouse");
        var cargo = (options.AppliesTo("Cargo"), cargoStock.Mode, cargoStock.MinOrderKg);
        var warehouse = (options.AppliesTo("Warehouse"), warehouseStock.Mode, warehouseStock.MinOrderKg);
        bool trade = DiagnosticStages.TradeGateEnabled;
        int maximumOrder = options.MaximumStorageOrderKg;
        var (revision, optionsRevision) = BriarRuntime.TradePolicyVersion;
        if (policyRevision == revision && tradeSettingsRevision == optionsRevision && cargo == cargoSettings &&
            warehouse == warehouseSettings && trade == tradeEnabled && maximumOrder == maximumOrderKg)
            return true;

        bool opening = policyRevision < 0;
        policyRevision = revision;
        tradeSettingsRevision = optionsRevision;
        cargoSettings = cargo;
        warehouseSettings = warehouse;
        tradeEnabled = trade;
        maximumOrderKg = maximumOrder;
        (policyInputs, previousPolicyInputs) = (previousPolicyInputs, policyInputs);
        policyInputs.Clear();
        policies.Clear();
        stockSkips.Clear();
        foreach (var policy in BriarRuntime.StorageOrderPolicies())
        {
            var (property, goods, role, rule, buy, sell) = policy;
            if (!options.AppliesTo(role) || options.StockFor(role).Mode != StockOrderSource.SavedRules)
                continue;
            var owner = (property, role);
            if (!policies.TryGetValue(owner, out var rules))
                policies.Add(owner, rules = new List<StockPolicy>());
            var plan = BriarRuntime.PlanStock(property, goods, role);
            var levels = StockOrderRule.WithBatchLimits(rule,
                plan.Local?.MinOrderKg ?? (plan.MinOrderKg > 0 ? plan.MinOrderKg : (int?)null), maximumOrder);
            rules.Add(new StockPolicy(goods, levels, buy, sell));
            if (!UiActors.Exists(EntityManager, property))
                continue;
            var actor = role == "Cargo" ? property : UiActors.Company(EntityManager, property);
            if (actor == Entity.Null)
                continue;

            var district = BriarRuntime.StockPolicyDistrict(property);
            var key = (actor, goods);
            // A global size edit leaves an owned search and refill intent identifiable.
            // The checkout rechecks the size before the native job books the order.
            var schedule = new StockLevels(levels.Minimum, levels.Target, levels.Maximum, levels.SellStart,
                levels.Reserve, levels.MinBatch, rule.MaxBatch, levels.IndependentFlow, levels.BalancedFlow);
            policyInputs[key] = new StockPolicyInputs(property, role, district, schedule, buy, sell,
                trade ? BriarRuntime.CaptureTradePolicy(property, goods, true) : default,
                trade ? BriarRuntime.CaptureTradePolicy(property, goods, false) : default);
            if (opening && (BriarRuntime.TryGetSavedStorageRefilling(property, goods, out bool restored) ? restored : rule.Refilling))
                filling.Add(key);
        }

        if (!opening)
        {
            bool Changed((Entity Actor, Resource Goods) key, bool buying) => !policyInputs.TryGetValue(key, out var current) ||
                !previousPolicyInputs.TryGetValue(key, out var previous) || !current.SameDirection(previous, buying);

            filling.RemoveWhere(key => Changed(key, buying: true));
            foreach (var key in lastRequest.Where(entry => Changed(entry.Key, entry.Value.Amount < 0)).Select(entry => entry.Key).ToArray())
                lastRequest.Remove(key);
            foreach (var key in retries.Keys.Where(key => Changed((key.Terminal, key.Goods), key.Buying) ||
                         retryPolicies.TryGetValue(key, out var counterparties) && !counterparties.IsCurrent()).ToArray())
            {
                retries.Remove(key);
                retryPolicies.Remove(key);
                reportedDeferrals.Remove(key);
            }
            var activeActors = new HashSet<Entity>(policyInputs.Keys.Select(key => key.Actor));
            foreach (var actor in nextRule.Keys.Where(actor => !activeActors.Contains(actor)).ToArray())
                nextRule.Remove(actor);
        }
        previousPolicyInputs.Clear();
        return true;
    }

    internal IEnumerable<(Entity Property, Resource Goods)> CaptureRefilling()
    {
        if (!DiagnosticStages.SavedStockOrdersEnabled || !RefreshPolicies())
            yield break;
        foreach (var entry in policies)
        {
            var (property, role) = entry.Key;
            var actor = role == "Cargo" ? property : UiActors.Company(EntityManager, property);
            if (!UiActors.Exists(EntityManager, actor))
                continue;
            foreach (var rule in entry.Value)
                if (filling.Contains((actor, rule.Goods)))
                    yield return (property, rule.Goods);
        }
    }

    private static long ReceivingRoom(BookingStock stock, string role, int maximum)
    {
        // Cargo2 applies the physical common capacity at rented warehouses.
        // Freight terminals keep their explicit per-resource capacity override.
        long room = stock.StorageReceivingRoom(maximum);
        return role == "Warehouse" ? Math.Min(room, stock.ReceivingRoom(maximum, capacityRequired: true)) : room;
    }

    private void RefillTerminals()
    {
        BriarRuntime.ObserveTradeSettings();
        if (!RefreshPolicies() || policies.Count == 0)
            return;
        pending.Clear();
        pendingActors.Clear();
        var manager = EntityManager;
        var budget = NativeBookingAcceptance.For(World);
        uint frame = simulation.frameIndex;
        foreach (var entry in policies)
        {
            var (property, role) = entry.Key;
            if (!UiActors.Exists(manager, property))
            {
                ObserveStockSkip(frame, property, Entity.Null, Resource.NoResource, "missing_property");
                continue;
            }

            bool cargo = role == "Cargo";
            var storage = cargo ? property : UiActors.Company(manager, property);
            if (pendingActors.Contains(storage))
                continue;
            if (!TryGetStoredGoods(manager, storage, cargo, out var storedGoods, out var skip))
            {
                ObserveStockSkip(frame, property, storage, Resource.NoResource, skip);
                continue;
            }
            long capacity = budget.Capacity(storage);
            if (capacity > 0)
                CollectRequest(manager, budget, property, role, storage, entry.Value, storedGoods, capacity, frame);
            else
                ObserveStockSkip(frame, property, storage, Resource.NoResource, "no_storage_capacity");
        }

        if (pending.Count == 0)
            return;

        if (!requestTraced)
            DiagnosticStages.Mark("STOCK_REFILL_BEFORE_REQUEST_ADD",
                $"frame={frame} goods={pending[0].Goods} signed_kg={pending[0].Request.Amount}");

        long writeStarted = NativeEngineTiming.Begin();
        try
        {
            // The native structural add synchronizes outstanding jobs itself. Add all
            // terminals in one operation before setting their individual payloads.
            if (pending.Count == 1)
            {
                var request = pending[0];
                manager.AddComponentData(request.Terminal,
                    new StorageTransfer { m_Resource = request.Goods, m_Amount = request.Request.Amount });
            }
            else
            {
                var terminals = new NativeArray<Entity>(pending.Count, Allocator.Temp,
                    NativeArrayOptions.UninitializedMemory);
                try
                {
                    for (int i = 0; i < pending.Count; i++)
                        terminals[i] = pending[i].Terminal;
                    AddBatch(manager, terminals);
                }
                finally
                {
                    terminals.Dispose();
                }
            }
        }
        finally
        {
            NativeEngineTiming.RecordStockWrite(writeStarted);
        }

        var observer = NativeTradeTrace.Refill;
        var orderObserver = NativeTradeTrace.StockOrder;
        foreach (var request in pending)
        {
            var (terminal, goods, submission, next) = request;
            int amount = submission.Amount;
            // The native transfer system owns booking, transport and delivery.
            var key = (terminal, goods);
            if (lastRequest.TryGetValue(key, out var previous) && !previous.Observed)
                ResetRetry(terminal, goods, previous.Amount < 0);
            lastRequest[key] = submission;
            nextRule[terminal] = next;
            if (!requestTraced)
            {
                DiagnosticStages.Mark("STOCK_REFILL_AFTER_REQUEST_ADD", $"frame={frame} goods={goods} signed_kg={amount}");
                requestTraced = true;
            }
            if (orderObserver != null)
            {
                try { orderObserver(frame, terminal, goods, amount); }
                catch (Exception error)
                {
                    NativeTradeTrace.StockOrder = orderObserver = null;
                    Mod.Log.Warn($"Cargo 3 disabled its stock order measurement observer: {error.Message}");
                }
            }
            if (observer == null || amount >= 0)
                continue;
            try
            {
                observer(frame, terminal, goods, -amount);
            }
            catch (Exception error)
            {
                NativeTradeTrace.Refill = observer = null;
                Mod.Log.Warn($"Cargo 3 disabled its refill measurement observer: {error.Message}");
            }
        }
    }

    private void AddBatch(EntityManager manager, NativeArray<Entity> terminals)
    {
        try
        {
            manager.AddComponent<StorageTransfer>(terminals);
            foreach (var request in pending)
                manager.SetComponentData(request.Terminal,
                    new StorageTransfer { m_Resource = request.Goods, m_Amount = request.Request.Amount });
        }
        catch
        {
            // All terminals were checked before the add and had no transfer.
            // If writing fails, discard the partial batch before the game reads it.
            manager.RemoveComponent<StorageTransfer>(terminals);
            throw;
        }
    }

    private void CollectRequest(EntityManager manager, BookingBudget budget, Entity property, string role,
        Entity terminal, List<StockPolicy> rules, Resource storedGoods, long capacity, uint frame)
    {
        if (!syncTraced)
            DiagnosticStages.Mark("STOCK_REFILL_BEFORE_ECS_SYNC");
        var stocks = manager.GetBuffer<Resources>(terminal, true);
        if (!syncTraced)
        {
            DiagnosticStages.Mark("STOCK_REFILL_AFTER_ECS_SYNC");
            syncTraced = true;
        }

        commitments.Clear();
        if (!ReadCommitments(budget, manager.GetBuffer<StorageTransferRequest>(terminal, true), out long allIncoming))
        {
            ObserveStockSkip(frame, property, terminal, Resource.NoResource, "invalid_native_booking");
            return;
        }
        ForgetStockSkip(property, terminal, Resource.NoResource);
        long used = budget.UsedStock(stocks);
        var district = BriarRuntime.StockPolicyDistrict(property);
        int first = nextRule.TryGetValue(terminal, out var next) ? next : 0;
        for (int offset = 0; offset < rules.Count; offset++)
        {
            int index = (first + offset) % rules.Count;
            var rule = rules[index];
            var goods = rule.Goods;
            if ((storedGoods & goods) == 0)
            {
                ObserveStockSkip(frame, property, terminal, goods, "resource_not_storable");
                continue;
            }

            var key = (terminal, goods);
            int stock = EconomyUtils.GetResources(goods, stocks);
            if (stock < 0)
            {
                ObserveStockSkip(frame, property, terminal, goods, "invalid_stock");
                continue;
            }
            commitments.TryGetValue(goods, out var inAndOut);
            var levels = rule.Levels;
            lastRequest.TryGetValue(key, out var last);
            bool lastWasBuy = last.Amount < 0;
            if (last.Amount != 0 && unchecked(frame - last.Frame) < StockRetrySchedule.InitialInterval &&
                (!lastWasBuy || stock + inAndOut.Incoming - inAndOut.Outgoing < levels.Target))
            {
                ObserveStockSkip(frame, property, terminal, goods, "recent_order");
                continue;
            }

            bool refilling = filling.Contains(key);
            var estimate = new BookingStock(stock, used, capacity, inAndOut.Incoming, allIncoming, inAndOut.Outgoing);
            long room = ReceivingRoom(estimate, role, levels.Maximum);
            bool buy = rule.Buy;
            bool sell = rule.Sell;
            if (district != Entity.Null)
            {
                buy = BriarRuntime.AllowsDistrictStockOrder(district, property, role, goods, true, buy);
                sell = BriarRuntime.AllowsDistrictStockOrder(district, property, role, goods, false, sell);
            }
            int amount = levels.Amount(stock, inAndOut.Incoming, inAndOut.Outgoing,
                room, 0, buy, sell, lastWasBuy, ref refilling);
            // Changes to free space matter when they alter the legal amount.
            var estimatedInputs = (amount, estimate.Stock, estimate.Incoming, estimate.Outgoing);
            var actual = estimate;
            bool couldChangeRefill = !levels.IndependentFlow || levels.BalancedFlow;
            bool canRevealBuy = buy && (room >= levels.MinBatch || couldChangeRefill && !refilling);
            bool canRevealSell = sell && !levels.IndependentFlow && stock - inAndOut.Outgoing - levels.Reserve >= levels.MinBatch;
            if (amount != 0 || budget.HasPotentialAdditionalCommitment(terminal, goods,
                incoming: canRevealSell || refilling && couldChangeRefill, outgoing: canRevealBuy))
            {
                // A stable hard rejection gets at most one expensive staged
                // commitment probe per original retry interval. Native booking or
                // amount changes cause a fresh probe on this stock update.
                if (amount != 0 && retries.TryGetValue((terminal, goods, amount < 0), out var retry) &&
                    retry.WaitsForProbe(frame, estimatedInputs))
                    continue;
                // A zero from the cheap native balances can hide an outgoing
                // commitment that takes projected stock below the refill threshold.
                actual = budget.OpeningStock(terminal, goods, includeStaged: true);
                if (actual.Stock < 0)
                {
                    ObserveStockSkip(frame, property, terminal, goods, "invalid_stock");
                    continue;
                }
                refilling = filling.Contains(key);
                room = Math.Min(room, ReceivingRoom(actual, role, levels.Maximum));
                amount = levels.Amount(actual.Stock, actual.Incoming, actual.Outgoing, room, 0,
                    buy, sell, lastWasBuy, ref refilling);
            }
            if (refilling)
                filling.Add(key);
            else
                filling.Remove(key);
            if (amount == 0)
            {
                if (NativeTradeTrace.StockSkip != null)
                    ObserveStockSkip(frame, property, terminal, goods, NoQuantityReason(levels, actual, room, buy, sell, refilling),
                        actual, room, levels);
                ResetRetry(terminal, goods, false);
                ResetRetry(terminal, goods, true);
                continue;
            }
            var submission = new Submission
            {
                Frame = frame,
                Inputs = (amount, actual.Stock, actual.Incoming, actual.Outgoing),
                Estimate = estimatedInputs
            };
            if (DefersRetry(terminal, goods, submission))
                continue;

            ForgetStockSkip(property, terminal, goods);
            if (NativeTradeTrace.StockPlanDecision != null)
                ObserveStockPlan(frame, terminal, goods, amount, actual, room, levels);
            if (pendingActors.Add(terminal))
                pending.Add((terminal, goods, submission, (index + 1) % rules.Count));
            break;
        }
    }

    private bool DefersRetry(Entity terminal, Resource goods, Submission submission)
    {
        var key = (terminal, goods, submission.Amount < 0);
        if (!retries.TryGetValue(key, out var schedule))
            return false;
        if (schedule.Inputs != submission.Inputs || schedule.Estimate != submission.Estimate)
        {
            retries.Remove(key);
            retryPolicies.Remove(key);
            if (reportedDeferrals.Remove(key))
                ReportRetry(submission.Frame, terminal, goods, submission.Amount, schedule.Due, "inputs_changed");
            return false;
        }
        if (schedule.Interval > StockRetrySchedule.InitialInterval && schedule.Defers(submission.Frame))
        {
            retries[key] = schedule.Probed(submission.Frame);
            if (NativeTradeTrace.StockRetry != null && reportedDeferrals.Add(key))
                ReportRetry(submission.Frame, terminal, goods, submission.Amount, schedule.Due, "retry_deferred");
            return true;
        }
        if (reportedDeferrals.Remove(key))
            ReportRetry(submission.Frame, terminal, goods, submission.Amount, schedule.Due, "retry_due");
        return false;
    }

    private void ResetRetry(Entity terminal, Resource goods, bool buying)
    {
        var key = (terminal, goods, buying);
        retries.Remove(key);
        retryPolicies.Remove(key);
        reportedDeferrals.Remove(key);
    }

    internal void ClearRetryState()
    {
        retries.Clear();
        retryPolicies.Clear();
        reportedDeferrals.Clear();
    }

    private static void ReportRetry(uint frame, Entity terminal, Resource goods, int signedAmount, uint due, string reason)
    {
        try { NativeTradeTrace.StockRetry?.Invoke(frame, terminal, goods, signedAmount, due, reason); }
        catch (Exception error)
        {
            NativeTradeTrace.StockRetry = null;
            Mod.Log.Warn($"Cargo 3 disabled its stock retry measurement observer: {error.Message}");
        }
    }

    private static string NoQuantityReason(StockOrderRule levels, BookingStock stock, long room, bool buy, bool sell, bool refilling)
    {
        if (!buy)
            return sell ? "buy_blocked_no_sale" : "both_trade_directions_blocked";
        long projected = stock.Stock + stock.Incoming - stock.Outgoing;
        if (projected >= levels.Target)
            return "target_already_covered";
        if ((!levels.IndependentFlow || levels.BalancedFlow) && !refilling)
            return "above_refill_start";
        if (room < levels.MinBatch)
            return "receiving_room_below_minimum";
        if (Math.Min(levels.MaxBatch, levels.Target - projected) < levels.MinBatch)
            return "quantity_below_minimum";
        return "no_legal_quantity";
    }

    private void ObserveStockSkip(uint frame, Entity property, Entity actor, Resource goods, string reason,
        BookingStock? stock = null, long room = 0, StockOrderRule levels = null)
    {
        var observer = NativeTradeTrace.StockSkip;
        if (observer == null)
            return;
        var key = (property, actor, goods);
        if (stockSkips.GetValueOrDefault(key) == reason)
            return;
        stockSkips[key] = reason;
        try
        {
            var detail = stock is { } balance && levels != null ?
                $"{reason} | stock_kg={balance.Stock} in_kg={balance.Incoming} out_kg={balance.Outgoing} " +
                $"room_kg={room} start_kg={levels.Minimum} target_kg={levels.Target} min_batch_kg={levels.MinBatch}" : reason;
            observer(frame, property, actor, goods, detail);
        }
        catch (Exception error)
        {
            NativeTradeTrace.StockSkip = null;
            Mod.Log.Warn($"Cargo 3 disabled its stock skip measurement observer: {error.Message}");
        }
    }

    private void ForgetStockSkip(Entity property, Entity actor, Resource goods)
    {
        if (NativeTradeTrace.StockSkip != null)
            stockSkips.Remove((property, actor, goods));
    }

    private static void ObserveStockPlan(uint frame, Entity actor, Resource goods, int amount, BookingStock stock,
        long receivingRoom, StockOrderRule levels)
    {
        var observer = NativeTradeTrace.StockPlanDecision;
        if (observer == null)
            return;
        try
        {
            observer(frame, actor, goods, amount, stock.Stock, stock.Incoming, stock.Outgoing,
                receivingRoom, levels.Minimum, levels.Target, levels.MinBatch,
                levels.MaxBatch == int.MaxValue ? 0 : levels.MaxBatch);
        }
        catch (Exception error)
        {
            NativeTradeTrace.StockPlanDecision = null;
            Mod.Log.Warn($"Cargo 3 disabled its stock plan measurement observer: {error.Message}");
        }
    }

    internal static int NativeRequestVolume(int stock, int target, int maximum, int minimumBatch, int maximumBatch)
    {
        int goal = maximum > 0 ? Math.Min(target, maximum) : target;
        int remaining = Math.Max(0, goal - Math.Max(stock, 0));
        int amount = maximumBatch > 0 ? Math.Min(remaining, maximumBatch) : remaining;
        return amount >= Math.Max(1, minimumBatch) ? amount : 0;
    }

    private bool TryGetStoredGoods(EntityManager manager, Entity station, bool cargo, out Resource storedGoods, out string skip)
    {
        storedGoods = Resource.NoResource;
        if (!UiActors.Exists(manager, station))
        {
            skip = "missing_storage_actor";
            return false;
        }
        if (cargo && !manager.HasComponent<CargoTransportStation>(station) ||
            !manager.HasComponent<StorageCompany>(station) || !manager.HasComponent<PrefabRef>(station))
        {
            skip = "missing_storage_components";
            return false;
        }
        if (!manager.HasBuffer<TripNeeded>(station))
        {
            skip = "missing_trip_needed";
            return false;
        }
        if (!manager.HasBuffer<Resources>(station) || !manager.HasBuffer<StorageTransferRequest>(station) ||
            !manager.HasBuffer<TradeCost>(station))
        {
            skip = "missing_storage_buffers";
            return false;
        }
        if (manager.HasComponent<StorageTransfer>(station) || manager.HasComponent<PathInformation>(station) ||
            manager.HasComponent<ResourceBuyer>(station) || manager.HasComponent<ResourceExporter>(station))
        {
            skip = "native_request_or_path_active";
            return false;
        }
        var prefab = manager.GetComponentData<PrefabRef>(station).m_Prefab;
        if (!manager.HasComponent<StorageCompanyData>(prefab))
        {
            skip = "missing_storage_prefab_data";
            return false;
        }

        var storage = manager.GetComponentData<StorageCompanyData>(prefab);
        if (manager.HasBuffer<InstalledUpgrade>(station))
        {
            var upgrades = manager.GetBuffer<InstalledUpgrade>(station, true);
            var prefabRefs = GetComponentLookup<PrefabRef>(true);
            var storageLookup = GetComponentLookup<StorageCompanyData>(true);
            UpgradeUtils.CombineStats(ref storage, upgrades, ref prefabRefs, ref storageLookup);
        }

        storedGoods = storage.m_StoredResources;
        skip = null;
        return true;
    }

    private bool ReadCommitments(BookingBudget budget, DynamicBuffer<StorageTransferRequest> bookings,
        out long allIncoming)
    {
        allIncoming = 0;
        foreach (var booking in bookings)
        {
            if (booking.m_Amount < 0)
                return false;
            if (booking.m_Amount == 0 || !budget.IsPhysical(booking.m_Resource))
                continue;
            commitments.TryGetValue(booking.m_Resource, out var quantity);
            if ((booking.m_Flags & StorageTransferFlags.Incoming) != 0)
            {
                quantity.Incoming += booking.m_Amount;
                allIncoming += booking.m_Amount;
            }
            else
                quantity.Outgoing += booking.m_Amount;
            commitments[booking.m_Resource] = quantity;
        }
        return true;
    }
}
