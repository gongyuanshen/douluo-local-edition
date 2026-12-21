using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulCoreService
{
    // A frozen 201 includes the signed sources through its own edition, never later ones.
    private static readonly SoulCoreShopPublicationSource?[] ShopPublications =
    [
        null,
        new(TemporaryVipSupplyCatalog.Version, TemporaryVipSupplyCatalog.SourceSha256),
        new(PermanentDressSupplyCatalog.Version, PermanentDressSupplyCatalog.SourceSha256),
        new(TimedDressSupplyCatalog.Version, TimedDressSupplyCatalog.SourceSha256),
        new(LuckyDrawSupplyCatalog.Version, LuckyDrawSupplyCatalog.SourceSha256),
        new(FestivalSendSupplyCatalog.Version, FestivalSendSupplyCatalog.SourceSha256),
        new(PermanentDressSupplyCatalog.Version, PermanentDressSupplyCatalog.Hh6SourceSha256),
        new(SoulCoreCatalog.Version, SoulCoreCatalog.SourceSha256)
    ];

    private static int ResolveShopPublication(SoulCoreReceipt receipt)
    {
        if (receipt.ShopPublicationSource is null) return 0;
        var edition = Array.IndexOf(ShopPublications, receipt.ShopPublicationSource);
        if (receipt.Command == 201 && receipt.Kind == "ScoreRead" && edition > 0) return edition;
        throw new InvalidDataException("SoulCore201 publication carries an unknown catalog source or provenance on a different command.");
    }

    internal static ShopRuntimeConfig[] FreezeShopPublications(ShopRuntimeConfig live, IReadOnlyDictionary<uint, NormalShopOffer> normalOffers)
    {
        // Original 201 predates explicit provenance for these exact base catalog sources.
        var included = new HashSet<(string Version, string Sha256)>
        {
            (NormalShopCatalog.Version, NormalShopCatalog.ManifestSha256),
            (EquipmentCatalog.LateVersion, EquipmentCatalog.LateManifestSha256),
            (NormalShopCatalog.RedPartnerExchangeVersion, HorseShopCatalog.SourceSha256),
            (SoulCoreCatalog.LegacyVersion, SoulCoreCatalog.LegacySourceSha256),
            (ForbiddenShopCatalog.Version, ForbiddenCatalog.ManifestSha256),
            (HorseShopCatalog.Version, HorseShopCatalog.SourceSha256),
            (GodKingCatalog.Version, GodKingCatalog.ManifestSha256),
            (PromotionShopCatalog.Version, PromotionShopCatalog.SourceSha256)
        };
        var editions = new ShopRuntimeConfig[ShopPublications.Length];
        for (var index = 0; index < editions.Length; index++)
        {
            if (ShopPublications[index] is { } source) included.Add((source.Version, source.SourceSha256));
            var tracked = live.Offers.Where(offer =>
                offer.OfferId is 40002 or 40003 ||
                normalOffers.TryGetValue(offer.OfferId, out var row) && included.Contains((row.RuleVersion, row.SourceSha256)));
            var config = live.Clone();
            config.Offers.Clear();
            config.Offers.Add(tracked.Select(offer => offer.Clone()));
            editions[index] = config;
        }
        return editions;
    }

    internal PurchaseShopItemResponse PurchaseScore(ulong accountId,PurchaseShopItemRequest request,ShopService shop)
    {
        ValidateScoreRequest(request);var key=Key(accountId,68,request.OpId);var hash=HashRequest(request.ToByteArray(),null);
        DateTimeOffset capturedAt=default;
        var captured=_store.CommitPublished(accountId,data=>
        {
            var account=WorldService.RequireAccount(data,accountId);var world=WorldService.ReadSavedWorld(account);RequireInitialized(account);
            var now=capturedAt=_clock.GetUtcNow();ResourceRecovery.Settle(world,now);
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(old.ReceiptFormat!=ReceiptFormat||old.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"SoulCore score-shop operation belongs to different source portions.");
                ValidateFrozen(old.SoulCoreReceipt!,key);RecruitService.Settle(world.Shop.Baseline,now);SettleReplayDay(data,account,world,now);var replay=PurchaseShopItemResponse.Parser.ParseFrom(old.SoulCoreReceipt!.Response);
                replay.Mutation=SoulCoreShopProtocol.ForReconcile(replay.Mutation,accountId);shop.Reconcile(replay.Mutation,world);replay.Mutation.Replayed=true;account.World=world.ToByteArray();return replay;
            }
            var before=Copy(account.SoulCore!);var worldBefore=world.ToByteArray();var partnersBefore=account.PartnerState!.ToArray();var draws=new List<SoulCoreDraw>();
            _rules.UpgradeToCurrent(account.SoulCore!);
            _rules.Settle(account.SoulCore!,world,now,upper=>SampleAndRecord(upper,draws));
            var response=ApplyScorePurchase(account,world,request,now,shop);
            account.SoulCore!.Sequence++;_rules.Validate(account.SoulCore);account.World=world.ToByteArray();
            Add(data,account,68,request.OpId,"ScoreBuy",request.ToByteArray(),null,before,worldBefore,partnersBefore,response.ToByteArray(),draws,now);return response;
        },(data,response,stamp)=>StampPublicationResponse(68,response.ToByteArray(),WorldService.RequireAccount(data,accountId),WorldService.ReadSavedWorld(WorldService.RequireAccount(data,accountId)),stamp,capturedAt));return PurchaseShopItemResponse.Parser.ParseFrom(captured.Payload.Span);
    }
    private void ValidateScoreRequest(PurchaseShopItemRequest request)
    {
        if(request.OpId.Length!=16||request.Quantity==0||!_catalog.ScoreOffers.ContainsKey(request.OfferId)||!request.Equals(new PurchaseShopItemRequest{OpId=request.OpId,OfferId=request.OfferId,Quantity=request.Quantity}))throw Reject(ResultCode.BadPayload,"SoulCore score purchase needs a valid soul-battle offer, positive source portions and 16-byte operation.");
    }
    private PurchaseShopItemResponse ApplyScorePurchase(AccountRecord account,EnterWorldResponse world,PurchaseShopItemRequest request,DateTimeOffset now,ShopService shop)
    {
        ValidateScoreRequest(request);return shop.ApplySourcePurchase(account,world,request,shop.SourceOffer(request.OfferId),now).Response;
    }
    internal GetShopConfigResponse ReadShop(ulong accountId,ShopService shop,Action<GetShopConfigResponse, EnterWorldResponse, DateTimeOffset> decorateWire)
    {
        DateTimeOffset? observedAt = null;
        var captured = _store.ResolveShopRead(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            RequireInitialized(account);
            var now = observedAt ?? throw new InvalidOperationException("Stable shop projection has no captured business time.");
            var core = account.SoulCore!;
            if (!IsCurrent(core, now) || !ShopService.PrepareUnchangedProjection(account, world, now)) return null;
            return Publish(shop.ProjectConfig(account, world), account, world, WorldPublicationPolicy.ForAccount(data, accountId), now);
        }, data =>
        {
            var stamp = WorldPublicationPolicy.ForAccount(data, accountId);
            var account=WorldService.RequireAccount(data,accountId);var world=WorldService.ReadSavedWorld(account);RequireInitialized(account);
            var now = observedAt ?? _clock.GetUtcNow();
            var recruitDay = account.RecruitU06?.BusinessDay;
            ResourceRecovery.Settle(world, now);
            RecruitU06Service.Settle(account, world, now);
            var core = account.SoulCore!;
            (SoulCoreProgress Core, byte[] World, List<SoulCoreDraw> Draws)? before = null;
            if (!IsCurrent(core, now))
            {
                List<SoulCoreDraw> draws = [];
                before = (Copy(core), world.ToByteArray(), draws);
                _rules.UpgradeToCurrent(core);
                _rules.Settle(core, world, now, upper => SampleAndRecord(upper, draws));
            }
            RecruitService.Settle(world.Shop.Baseline, now);
            var response = shop.ProjectConfig(account, world);
            var wire = world.ToByteArray();
            var changed = before.HasValue || recruitDay != account.RecruitU06?.BusinessDay || !wire.AsSpan().SequenceEqual(account.World);
            account.World = wire;
            if (before is { } previous)
            {
                core.Sequence++;
                Add(data, account, 201, ByteString.CopyFrom(Guid.NewGuid().ToByteArray()), "ScoreRead", [], null,
                    previous.Core, previous.World, account.PartnerState!,
                    shop.ProjectFrozenCoreShop(account, world, ShopPublications.Length - 1).ToByteArray(), previous.Draws, now);
            }
            if (!changed)
            {
                // An unchanged shop read can return without FinishMutation; changed drafts receive its complete final audit.
                FormationReceiptPolicy.Validate(data);
                stamp = _store.ResolveUnchangedShopStamp(data, stamp);
            }
            return (Publish(response, account, world, stamp, now), changed);
        }, data => ShopService.TryCaptureStableRead(data, accountId, _clock, out observedAt));
        return GetShopConfigResponse.Parser.ParseFrom(captured);

        static bool IsCurrent(SoulCoreProgress core, DateTimeOffset now) =>
            core.Day == SoulCoreRules.Day(now) && core.ShopSlotMs == SoulCoreRules.Slot(now);

        byte[] Publish(GetShopConfigResponse response, AccountRecord account, EnterWorldResponse world,
            WorldPublicationStamp stamp, DateTimeOffset at)
        {
            // Only the live transport sees feature rows; bind that exact body in its wire stamp.
            decorateWire(response, world, at);
            return StampPublicationResponse(201, response.ToByteArray(), account, world, stamp, at);
        }
    }
}
