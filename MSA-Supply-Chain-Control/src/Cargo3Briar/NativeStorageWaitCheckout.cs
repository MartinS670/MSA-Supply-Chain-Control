using System;
using System.Collections.Generic;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Unity.Entities;

namespace Cargo3.Briar;

// Snapshots only checkout paths for goods with an active policy wait. Other
// ready native orders for the same goods participate in collision detection.
internal sealed class NativeStorageWaitCheckout
{
    private readonly List<Attempt> attempts = new();
    private readonly List<Receipt> receipts = new();
    private readonly Dictionary<(Resource Goods, Entity From, Entity To, int Flags), LegOwner> owners = new();
    private readonly Dictionary<(Resource Goods, Entity Seller, Entity Buyer), (long Kg, int Attempts)> authorized = new();
    private readonly List<NativeFreeStorageRules.Leg<Entity>> scratch = new();
    private Resource watchedGoods, uncertainGoods;
    private uint frame;
    private int revision;

    private readonly struct Attempt
    {
        internal readonly Entity Carrier;
        internal readonly PathInformation Path;
        internal readonly Resource Goods;
        internal readonly int SignedAllowed;
        internal readonly bool Watched;

        internal Attempt(Entity carrier, PathInformation path, Resource goods, int signedAllowed, bool watched) =>
            (Carrier, Path, Goods, SignedAllowed, Watched) = (carrier, path, goods, signedAllowed, watched);
    }

    private readonly struct Receipt
    {
        internal readonly Attempt Attempt;
        internal readonly NativeFreeStorageRules.Leg<Entity>[] Legs;
        internal readonly StorageWaitBookingProof.LegAmounts[] Before;

        internal Receipt(Attempt attempt, NativeFreeStorageRules.Leg<Entity>[] legs,
            StorageWaitBookingProof.LegAmounts[] before) => (Attempt, Legs, Before) = (attempt, legs, before);
    }

    private readonly struct LegOwner
    {
        internal readonly Entity Seller, Buyer;
        internal readonly bool Shared;

        internal LegOwner(Entity seller, Entity buyer, bool shared = false) =>
            (Seller, Buyer, Shared) = (seller, buyer, shared);
    }

    internal bool HasPending => receipts.Count != 0;

    internal void Clear()
    {
        attempts.Clear();
        receipts.Clear();
        owners.Clear();
        authorized.Clear();
        scratch.Clear();
        watchedGoods = uncertainGoods = Resource.NoResource;
    }

    internal void Add(Entity carrier, PathInformation path, Resource goods, int signedAllowed, bool watched)
    {
        attempts.Add(new Attempt(carrier, path, goods, signedAllowed, watched));
        if (watched)
            watchedGoods |= goods;
    }

    internal void Capture(EntityManager manager, uint currentFrame, int policyRevision)
    {
        if (watchedGoods == Resource.NoResource)
        {
            attempts.Clear();
            return;
        }

        frame = currentFrame;
        revision = policyRevision;
        foreach (var attempt in attempts)
        {
            var goods = attempt.Goods;
            if ((watchedGoods & goods) == 0 || (uncertainGoods & goods) != 0)
                continue;
            var seller = attempt.Path.m_Origin;
            var buyer = attempt.Path.m_Destination;
            scratch.Clear();
            if (!NativeFreeStorageRules.OwnerMatches(attempt.Carrier, seller, buyer, attempt.SignedAllowed) ||
                !manager.HasBuffer<PathElement>(attempt.Carrier) ||
                !NativeFreeStoragePath.TryReadLegs(manager, attempt.Path,
                    manager.GetBuffer<PathElement>(attempt.Carrier, true), scratch, out _))
            {
                // An unresolved competing route could have written any of this
                // good's legs. Do not attribute its changes to another order.
                uncertainGoods |= goods;
                continue;
            }

            var pair = (goods, seller, buyer);
            authorized.TryGetValue(pair, out var prior);
            authorized[pair] = (prior.Kg + Math.Abs((long)attempt.SignedAllowed), prior.Attempts + 1);
            foreach (var leg in scratch)
            {
                var key = (goods, leg.From, leg.To, leg.Flags);
                if (!owners.TryGetValue(key, out var owner))
                    owners.Add(key, new LegOwner(seller, buyer));
                else if (!owner.Shared && (owner.Seller != seller || owner.Buyer != buyer))
                    owners[key] = new LegOwner(owner.Seller, owner.Buyer, shared: true);
            }

            if (!attempt.Watched)
                continue;
            var legs = scratch.ToArray();
            var amounts = new StorageWaitBookingProof.LegAmounts[legs.Length];
            for (int i = 0; i < legs.Length; i++)
                amounts[i] = ReadLeg(manager, goods, legs[i]);
            receipts.Add(new Receipt(attempt, legs, amounts));
        }
        attempts.Clear();
    }

    internal void Confirm(EntityManager manager, uint currentFrame, int policyRevision,
        Action<Entity, Entity, Entity, Resource, int> complete)
    {
        try
        {
            if (frame != currentFrame || revision != policyRevision)
                return;
            // Route decoding caps the number of native legs. Reuse these spans
            // across this small checkout batch and avoid post-job allocations.
            Span<StorageWaitBookingProof.LegAmounts> after = stackalloc StorageWaitBookingProof.LegAmounts[256];
            Span<bool> attributable = stackalloc bool[256];
            foreach (var receipt in receipts)
            {
                var attempt = receipt.Attempt;
                var goods = attempt.Goods;
                if ((uncertainGoods & goods) != 0)
                    continue;
                var seller = attempt.Path.m_Origin;
                var buyer = attempt.Path.m_Destination;
                var pair = (goods, seller, buyer);
                var approved = authorized[pair];
                if (approved.Kg == 0)
                    continue;
                if (!LastPartnerIs(manager, seller, buyer) || !LastPartnerIs(manager, buyer, seller))
                    continue;

                int count = receipt.Legs.Length;
                for (int i = 0; i < count; i++)
                {
                    var leg = receipt.Legs[i];
                    after[i] = ReadLeg(manager, goods, leg);
                    attributable[i] = !owners[(goods, leg.From, leg.To, leg.Flags)].Shared;
                }
                if (StorageWaitBookingProof.TryConfirm(receipt.Before, after.Slice(0, count),
                    attributable.Slice(0, count), approved.Kg, out long booked))
                {
                    authorized[pair] = default;
                    complete(attempt.Carrier, seller, buyer, goods,
                        approved.Attempts == 1 && booked <= int.MaxValue ? (int)booked : 0);
                }
            }
        }
        finally { Clear(); }
    }

    private static bool LastPartnerIs(EntityManager manager, Entity actor, Entity counterparty) =>
        manager.Exists(actor) && manager.HasComponent<StorageCompany>(actor) &&
        manager.GetComponentData<StorageCompany>(actor).m_LastTradePartner == counterparty;

    private static StorageWaitBookingProof.LegAmounts ReadLeg(EntityManager manager, Resource goods,
        NativeFreeStorageRules.Leg<Entity> leg)
    {
        var outgoing = (StorageTransferFlags)leg.Flags;
        return new StorageWaitBookingProof.LegAmounts(
            ReadAmount(manager, leg.From, leg.To, goods, outgoing),
            ReadAmount(manager, leg.To, leg.From, goods, outgoing | StorageTransferFlags.Incoming));
    }

    private static long ReadAmount(EntityManager manager, Entity owner, Entity target, Resource goods,
        StorageTransferFlags flags)
    {
        if (!manager.Exists(owner) || !manager.HasBuffer<StorageTransferRequest>(owner))
            return -1;
        long amount = 0;
        // Reading the buffer completes native HandleTransfersJob's writes. Its
        // command-buffer removals of request/path need not have played back yet.
        foreach (var row in manager.GetBuffer<StorageTransferRequest>(owner, true))
        {
            if (row.m_Target != target || row.m_Resource != goods || row.m_Flags != flags)
                continue;
            if (row.m_Amount < 0)
                return -1;
            amount += row.m_Amount;
        }
        return amount;
    }
}
