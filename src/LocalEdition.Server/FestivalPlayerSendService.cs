using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Hero.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class FestivalPlayerSendService
{
    public const string Version = FestivalPlayerSendCatalog.Version;
    public const string CandyUseReceiptFormat = FestivalPlayerSendCatalog.CandyUseVersion;

    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly BanxiaResourceCatalog _resources;
    private readonly HeroGrowth _growth;
    private readonly uint[] _allItemIds;
    private readonly Func<int, int> _draw;

    public FestivalPlayerSendService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? draw = null)
    {
        _store = store;
        _clock = clock;
        _resources = new BanxiaResourceCatalog(catalogRoot);
        _growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        _draw = draw ?? RandomNumberGenerator.GetInt32;

        var itemBytes = File.ReadAllBytes(Path.Combine(catalogRoot, "ItemCatalog.bytes"));
        var ids = ClientItemCatalog.Parser.ParseFrom(itemBytes).Definitions.Select(x => x.DefinitionId)
            .Concat(new SixBoxDependencyCatalog(catalogRoot).Definitions.Select(x => x.DefinitionId))
            .Concat(new TitleSourceGiftCatalog(catalogRoot).Definitions.Select(x => x.DefinitionId))
            .Concat(DivineWingSourceCatalog.Shared.ExtraDefinitions.Select(x => x.DefinitionId))
            .Append(WonderlandMediumResourcePackCatalog.ItemId)
            .Distinct()
            .OrderBy(x => x)
            .ToArray();
        _allItemIds = ids;
        _ = FestivalPlayerSendCatalog.Shared;
    }

    public bool IsActivated => FestivalPlayerSendMigration.IsActivated(_store.Read());

    public static bool IsSendReceipt(OperationRecord record) =>
        record.ReceiptFormat == Version || record.FestivalSendUseReceipt is not null;

    public static bool IsCandyUseReceipt(OperationRecord record) =>
        record.ReceiptFormat == CandyUseReceiptFormat || record.FestivalCandyUseReceipt is not null;

    public static bool IsAnyReceipt(OperationRecord record) =>
        IsSendReceipt(record) || IsCandyUseReceipt(record);

    public ItemUseMutation Use(ulong accountId, UseDirectItemRequest request)
    {
        ValidateWireRequest(request);
        var wire = request.ToByteArray();
        var hash = FormationReceiptPolicy.Hash(wire);
        var key = FormattableString.Invariant($"{accountId}/53/{Convert.ToHexString(request.OperationId.Span)}");

        return _store.Commit(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            if (account.World is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "Festival item use requires an existing role.");
            var now = _clock.GetUtcNow();

            if (data.Operations.TryGetValue(key, out var saved))
            {
                FormationReceiptPolicy.RequireCurrent(data);
                FestivalPlayerSendMigration.RequireActivated(data);
                if (FestivalPlayerSendCatalog.IsSendItem(request.ItemId))
                    ValidateSendOperation(saved, key, 53, _growth, _allItemIds);
                else
                    ValidateCandyOperation(saved, key, 53, _allItemIds);

                if (saved.RequestSha256 != hash)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Festival item-use operation ID was committed with different parameters.");

                var replayWorld = EnterWorldResponse.Parser.ParseFrom(account.World);
                ResourceRecovery.Settle(replayWorld, now);
                var replay = ItemUseMutation.Parser.ParseFrom(saved.Response);
                Reconcile(replay, replayWorld);
                replay.Replayed = true;
                account.World = replayWorld.ToByteArray();
                return replay;
            }

            FormationReceiptPolicy.RequireCurrent(data);
            FestivalPlayerSendMigration.RequireActivated(data);

            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            ResourceRecovery.Settle(world, now);
            account.World = world.ToByteArray();

            if (FestivalPlayerSendCatalog.IsCandyItem(request.ItemId))
            {
                var beforeBytes = JsonSerializer.SerializeToUtf8Bytes(account);
                var mutation = ApplyCandyUse(world, request.Quantity);
                account.World = world.ToByteArray();
                var candyReceipt = new FestivalCandyUseReceipt(
                    FestivalPlayerSendCatalog.SourceSha256,
                    accountId,
                    request.ItemId,
                    request.Quantity,
                    wire,
                    beforeBytes,
                    FormationReceiptPolicy.Hash(account.World),
                    FormationReceiptPolicy.Hash(account.PartnerState!));
                var candyOp = new OperationRecord
                {
                    ReceiptFormat = CandyUseReceiptFormat,
                    FestivalCandyUseReceipt = candyReceipt,
                    RequestSha256 = hash,
                    Response = mutation.ToByteArray(),
                    CommittedAtMs = now.ToUnixTimeMilliseconds(),
                    ResourceRuleVersion = BanxiaResourceCatalog.Version,
                    ResourceSourceSha256 = _resources.SourceSha256
                };
                ValidateCandyOperation(candyOp, key, 53, _allItemIds);
                data.Operations.Add(key, candyOp);
                _store.RegisterFinalReceipt(data, key, candyOp);
                return mutation;
            }

            var rule = FestivalPlayerSendCatalog.Shared.SendItems[request.ItemId];
            var beforeSender = JsonSerializer.SerializeToUtf8Bytes(account);
            var eligibleIds = EligibleFriendIds(data, accountId, _growth);
            var atMs = now.ToUnixTimeMilliseconds();
            if (atMs <= 0)
                throw new InvalidDataException("Festival player-send clock is nonpositive.");

            var senderActor = CaptureActor(account, world, _growth);
            int? friendRoll = null;
            ulong? receiverId = null;
            AccountRecord? receiverAccount = null;
            byte[]? beforeReceiver = null;
            int templateRoll;
            FestivalNoticeTemplate template;
            FestivalSendActorSnapshot? targetActor = null;
            int thresholdBp = FestivalPlayerSendCatalog.Shared.SurpriseThresholdBp(eligibleIds.Length);
            int? surpriseRoll = null;
            bool surpriseGranted = false;
            ulong? surpriseMailId = null;
            byte[]? frozenMailBytes = null;
            string? afterReceiverWorldSha = null;

            if (eligibleIds.Length == 0)
            {
                templateRoll = Sample(_draw, rule.Pool998.Count);
                template = FestivalNoticeCatalog.Require(rule.Pool998[templateRoll]);
                if (template.Dmtype != 3)
                    throw new InvalidDataException("Solo 998 festival template must be single-person dmtype=3.");
            }
            else
            {
                friendRoll = Sample(_draw, eligibleIds.Length);
                receiverId = eligibleIds[friendRoll.Value];
                receiverAccount = WorldService.RequireAccount(data, receiverId.Value);
                beforeReceiver = JsonSerializer.SerializeToUtf8Bytes(receiverAccount);
                var receiverWorld = WorldService.ReadSavedWorld(receiverAccount);

                templateRoll = Sample(_draw, rule.Pool999.Count);
                template = FestivalNoticeCatalog.Require(rule.Pool999[templateRoll]);
                if (template.Dmtype is 1 or 2)
                    targetActor = CaptureActor(receiverAccount, receiverWorld, _growth);

                surpriseRoll = Sample(_draw, 10000);
                surpriseGranted = surpriseRoll.Value < thresholdBp;
                if (surpriseGranted)
                {
                    var mail = AppendSurpriseMail(receiverWorld, rule, senderActor.Name, checked((ulong)atMs));
                    surpriseMailId = mail.MailId;
                    frozenMailBytes = mail.ToByteArray();
                    receiverAccount.World = receiverWorld.ToByteArray();
                }
                afterReceiverWorldSha = FormationReceiptPolicy.Hash(receiverAccount.World!);
            }

            var sendMutation = ApplySenderUse(world, rule);
            account.World = world.ToByteArray();

            var sendReceipt = new FestivalSendUseReceipt(
                FestivalPlayerSendCatalog.SourceSha256,
                FestivalNoticeCatalog.SourceSha256,
                accountId,
                request.ItemId,
                wire,
                beforeSender,
                beforeReceiver,
                eligibleIds,
                friendRoll,
                receiverId,
                templateRoll,
                template.Id,
                template.Dmtype,
                thresholdBp,
                surpriseRoll,
                surpriseGranted,
                surpriseMailId,
                frozenMailBytes,
                senderActor,
                targetActor,
                FormationReceiptPolicy.Hash(account.World),
                FormationReceiptPolicy.Hash(account.PartnerState!),
                afterReceiverWorldSha);

            var sendOp = new OperationRecord
            {
                ReceiptFormat = Version,
                FestivalSendUseReceipt = sendReceipt,
                RequestSha256 = hash,
                Response = sendMutation.ToByteArray(),
                CommittedAtMs = atMs,
                ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = _resources.SourceSha256
            };
            ValidateSendOperation(sendOp, key, 53, _growth, _allItemIds);
            data.Operations.Add(key, sendOp);
            _store.RegisterFinalReceipt(data, key, sendOp);
            return sendMutation;
        });
    }

    public static void ValidateWireRequest(UseDirectItemRequest request)
    {
        if (request.OperationId.Length != 16 || !FestivalPlayerSendCatalog.IsHandledItem(request.ItemId) || request.Quantity == 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "Festival item use requires a 16-byte operation ID, valid festival item ID and positive quantity.");
        if (FestivalPlayerSendCatalog.IsSendItem(request.ItemId) && request.Quantity != 1)
            throw new CommandRejectedException(ResultCode.BadPayload, "Festival usetype=7 greeting cards and horns require exact single-item quantity=1.");
        var canonical = new UseDirectItemRequest
        {
            OperationId = request.OperationId,
            ItemId = request.ItemId,
            Quantity = request.Quantity
        };
        if (!request.ToByteArray().AsSpan().SequenceEqual(canonical.ToByteArray()))
            throw new CommandRejectedException(ResultCode.BadPayload, "Festival item use requires canonical protobuf wire bytes.");
    }

    public static ulong[] EligibleFriendIds(SaveData data, ulong senderAccountId, HeroGrowth growth)
    {
        if (data.Forbidden?.Friends is not { } graph)
            return [];
        var candidates = graph.Accepted
            .Where(row => row.FirstAccountId == senderAccountId || row.SecondAccountId == senderAccountId)
            .Select(row => row.FirstAccountId == senderAccountId ? row.SecondAccountId : row.FirstAccountId)
            .Where(id => id != 0 && id != senderAccountId).ToHashSet();
        if (candidates.Count == 0) return [];
        if (data.FriendEnergy is { } relations)
            candidates.ExceptWith(relations.Blocks.Where(row => row.AccountId == senderAccountId || row.TargetId == senderAccountId)
                .Select(row => row.AccountId == senderAccountId ? row.TargetId : row.AccountId));
        if (candidates.Count == 0) return [];
        var roles = data.Accounts.Where(row => row.World is not null && candidates.Contains(row.AccountId)).ToDictionary(row => row.AccountId);

        var result = new List<ulong>(candidates.Count);
        foreach (var peerId in candidates.Order())
        {
            if (!roles.TryGetValue(peerId, out var peer) || !TryCaptureActor(peer, ReadActorWorld(peer), growth, out _)) continue;
            result.Add(peerId);
        }
        return result.ToArray();
    }

    private static EnterWorldResponse ReadActorWorld(AccountRecord account)
    {
        var world = new EnterWorldResponse();
        using var input = new CodedInputStream(account.World);
        var profile = WireFormat.MakeTag(EnterWorldResponse.ProfileFieldNumber, WireFormat.WireType.LengthDelimited);
        var ready = WireFormat.MakeTag(EnterWorldResponse.ReadyFieldNumber, WireFormat.WireType.LengthDelimited);
        var heroes = WireFormat.MakeTag(EnterWorldResponse.HeroesFieldNumber, WireFormat.WireType.LengthDelimited);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag == profile) input.ReadMessage(world.Profile ??= new ProfileDomainBlock());
            else if (tag == ready) input.ReadMessage(world.Ready ??= new WorldReadyBarrier());
            else if (tag == heroes)
            {
                var block = new HeroDomainBlock();
                input.ReadMessage(block);
                world.Heroes.Add(block);
            }
            else input.SkipLastField();
        }
        if (world.Profile?.Baseline?.Role?.PlayerId != account.AccountId || world.Ready is null)
            throw new InvalidDataException($"Saved world for account {account.AccountId} has invalid role identity or lacks its Ready barrier.");
        return world;
    }

    public static bool IsSurpriseMail(SaveData data, ulong receiverAccountId, MailEntry mail) =>
        SurpriseMailSources(data).Any(fact => fact.ReceiverAccountId == receiverAccountId && fact.SurpriseMailId == mail.MailId);

    private static IEnumerable<FestivalSendUseReceipt> SurpriseMailSources(SaveData data) =>
        (data.FormationReceiptAudit?.CurrentReceipts ?? [])
            .Select(entry => data.Operations[entry.OperationKey].FestivalSendUseReceipt)
            .OfType<FestivalSendUseReceipt>()
            .Where(fact => fact.SurpriseGranted);

    internal static ILookup<(ulong? Receiver, ulong? MailId), FestivalSendUseReceipt> IndexSurpriseMailSources(SaveData data) =>
        SurpriseMailSources(data).ToLookup(fact => (fact.ReceiverAccountId, fact.SurpriseMailId));

    public static void RequireSurpriseMail(SaveData data, ulong receiverAccountId, MailEntry mail)
    {
        FormationReceiptPolicy.RequireCurrent(data);
        FestivalPlayerSendMigration.RequireActivated(data);
        VerifySurpriseMail(mail, SurpriseMailSources(data).Where(fact => fact.ReceiverAccountId == receiverAccountId && fact.SurpriseMailId == mail.MailId));
    }

    internal static void VerifySurpriseMail(MailEntry mail, IEnumerable<FestivalSendUseReceipt> sources)
    {
        var matches = sources.Take(2).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("Festival surprise mail has no unique signed player-send source receipt.");
        var frozen = MailEntry.Parser.ParseFrom(matches[0].FrozenMail!);
        var check = mail.Clone();
        check.Read = false;
        check.Claimed = false;
        if (!check.Equals(frozen))
            throw new InvalidDataException("Festival surprise mail content or attachments differ from frozen signed receipt.");
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        FestivalPlayerSendMigration.ValidateState(data);
        if (!FestivalPlayerSendMigration.IsActivated(data))
            return;

        var expectedMails = new Dictionary<(ulong ReceiverId, ulong MailId), MailEntry>();
        foreach (var entry in data.FormationReceiptAudit!.CurrentReceipts)
        {
            var record = data.Operations[entry.OperationKey];
            if (IsSendReceipt(record))
            {
                ValidateSendOperation(record, entry.OperationKey, entry.Command, _growth, _allItemIds);
                var fact = record.FestivalSendUseReceipt!;
                if (fact.SurpriseGranted)
                {
                    var mail = MailEntry.Parser.ParseFrom(fact.FrozenMail!);
                    if (!expectedMails.TryAdd((fact.ReceiverAccountId!.Value, mail.MailId), mail))
                        throw new InvalidDataException("Duplicate festival surprise mail identity in signed history.");
                }
            }
            else if (IsCandyUseReceipt(record))
            {
                ValidateCandyOperation(record, entry.OperationKey, entry.Command, _allItemIds);
            }
        }

        foreach (var account in data.Accounts.Where(a => a.World is not null))
        {
            foreach (var mail in WorldService.ReadSavedWorld(account).Mailbox.Baseline.Mails)
            {
                var key = (account.AccountId, mail.MailId);
                if (expectedMails.Remove(key, out var frozen))
                {
                    var comparable = mail.Clone();
                    comparable.Read = false;
                    comparable.Claimed = false;
                    if (!comparable.Equals(frozen))
                        throw new InvalidDataException("Saved festival surprise mail differs from its signed player-send receipt.");
                }
            }
        }

        if (expectedMails.Count != 0)
            throw new InvalidDataException("A signed festival surprise mail is missing from its recipient's actual mailbox.");
    }

    internal static void ValidateSendOperation(OperationRecord record, string key, ushort command, HeroGrowth? growth = null, uint[]? allItemIds = null)
    {
        if (!IsSendReceipt(record)) return;
        if (record.ReceiptFormat != Version || command != 53 ||
            record.FestivalSendUseReceipt is not { } fact ||
            record.FestivalCandyUseReceipt is not null ||
            record.FestivalSendSupplyPurchase is not null ||
            fact.SourceSha256 != FestivalPlayerSendCatalog.SourceSha256 ||
            fact.NoticeSourceSha256 != FestivalNoticeCatalog.SourceSha256 ||
            !FestivalPlayerSendCatalog.IsSendItem(fact.ItemDefinitionId) ||
            record.CommittedAtMs <= 0 ||
            record.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Festival player-send receipt lacks complete source markers.");

        var parts = key.Split('/');
        var request = UseDirectItemRequest.Parser.ParseFrom(fact.Request);
        ValidateWireRequest(request);
        if (parts.Length != 3 ||
            parts[0] != fact.SenderAccountId.ToString(CultureInfo.InvariantCulture) ||
            parts[1] != "53" ||
            parts[2] != Convert.ToHexString(request.OperationId.Span) ||
            request.ItemId != fact.ItemDefinitionId ||
            request.Quantity != 1 ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request))
            throw new InvalidDataException("Festival player-send receipt key or request digest mismatch.");

        var senderAccount = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeSenderAccount)
            ?? throw new InvalidDataException("Festival player-send sender snapshot is null.");
        if (senderAccount.AccountId != fact.SenderAccountId || senderAccount.World is null)
            throw new InvalidDataException("Festival player-send sender identity mismatch.");
        var senderWorld = WorldService.ReadSavedWorld(senderAccount);

        if (fact.SenderActor is null || fact.SenderActor.PlayerId != fact.SenderAccountId ||
            fact.SenderActor.Quality == 0 || string.IsNullOrWhiteSpace(fact.SenderActor.Name))
            throw new InvalidDataException("Festival player-send sender actor is incomplete.");
        AdminNoticeService.Plain(fact.SenderActor.Name);
        if (growth is not null)
        {
            var expectedSenderActor = CaptureActor(senderAccount, senderWorld, growth);
            if (expectedSenderActor != fact.SenderActor)
                throw new InvalidDataException("Festival player-send sender actor differs from frozen world state.");
        }

        var rule = FestivalPlayerSendCatalog.Shared.SendItems[fact.ItemDefinitionId];
        if (fact.EligibleFriendIds is null ||
            !fact.EligibleFriendIds.SequenceEqual(fact.EligibleFriendIds.Distinct().OrderBy(x => x)) ||
            fact.EligibleFriendIds.Any(id => id == 0 || id == fact.SenderAccountId))
            throw new InvalidDataException("Festival player-send eligible friend list is unsorted, duplicated or self-referential.");

        var expectedThreshold = FestivalPlayerSendCatalog.Shared.SurpriseThresholdBp(fact.EligibleFriendIds.Length);
        if (fact.SurpriseThresholdBp != expectedThreshold)
            throw new InvalidDataException("Festival player-send surprise threshold differs from formula.");

        if (fact.EligibleFriendIds.Length == 0)
        {
            if (fact.FriendRoll is not null || fact.ReceiverAccountId is not null || fact.BeforeReceiverAccount is not null ||
                fact.AfterReceiverWorldSha256 is not null || fact.TargetActor is not null ||
                fact.SurpriseRoll is not null || fact.SurpriseGranted || fact.SurpriseMailId is not null || fact.FrozenMail is not null ||
                fact.TemplateRoll < 0 || fact.TemplateRoll >= rule.Pool998.Count ||
                rule.Pool998[fact.TemplateRoll] != fact.FestivalTemplateId)
                throw new InvalidDataException("Solo festival player-send receipt violated 998 single-person invariants.");
            var soloTemplate = FestivalNoticeCatalog.Require(fact.FestivalTemplateId);
            if (soloTemplate.Dmtype != 3 || fact.Dmtype != 3)
                throw new InvalidDataException("Solo festival player-send template must have dmtype=3.");
        }
        else
        {
            if (fact.FriendRoll is not { } fRoll || fRoll < 0 || fRoll >= fact.EligibleFriendIds.Length ||
                fact.ReceiverAccountId != fact.EligibleFriendIds[fRoll] ||
                fact.BeforeReceiverAccount is not { Length: > 0 } ||
                fact.AfterReceiverWorldSha256 is null ||
                fact.TemplateRoll < 0 || fact.TemplateRoll >= rule.Pool999.Count ||
                rule.Pool999[fact.TemplateRoll] != fact.FestivalTemplateId ||
                fact.SurpriseRoll is not { } sRoll || sRoll is < 0 or >= 10000 ||
                fact.SurpriseGranted != (sRoll < expectedThreshold))
                throw new InvalidDataException("Friend festival player-send rolls or receiver snapshot are invalid.");

            var receiverAccount = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeReceiverAccount)
                ?? throw new InvalidDataException("Festival player-send receiver snapshot is null.");
            if (receiverAccount.AccountId != fact.ReceiverAccountId.Value || receiverAccount.World is null)
                throw new InvalidDataException("Festival player-send receiver identity mismatch.");
            var receiverWorld = WorldService.ReadSavedWorld(receiverAccount);

            var template = FestivalNoticeCatalog.Require(fact.FestivalTemplateId);
            if (fact.Dmtype != template.Dmtype)
                throw new InvalidDataException("Festival player-send dmtype mismatch.");
            if (template.Dmtype is 1 or 2)
            {
                if (fact.TargetActor is null || fact.TargetActor.PlayerId != receiverAccount.AccountId ||
                    fact.TargetActor.PlayerId == fact.SenderAccountId ||
                    fact.TargetActor.Quality == 0 || string.IsNullOrWhiteSpace(fact.TargetActor.Name))
                    throw new InvalidDataException("Two-person festival player-send receipt lost valid target actor.");
                AdminNoticeService.Plain(fact.TargetActor.Name);
                if (growth is not null && CaptureActor(receiverAccount, receiverWorld, growth) != fact.TargetActor)
                    throw new InvalidDataException("Two-person festival player-send target actor differs from receiver world.");
            }
            else if (fact.TargetActor is not null)
            {
                throw new InvalidDataException("Single-person dmtype=3 festival template must not set TargetActor.");
            }

            if (fact.SurpriseGranted)
            {
                var expectedMail = AppendSurpriseMail(receiverWorld, rule, fact.SenderActor.Name, checked((ulong)record.CommittedAtMs));
                if (fact.SurpriseMailId != expectedMail.MailId || fact.FrozenMail is null ||
                    !fact.FrozenMail.AsSpan().SequenceEqual(expectedMail.ToByteArray()))
                    throw new InvalidDataException("Festival surprise mail bytes differ from deterministic mail construction.");
                receiverAccount.World = receiverWorld.ToByteArray();
            }
            else if (fact.SurpriseMailId is not null || fact.FrozenMail is not null)
            {
                throw new InvalidDataException("Non-winning festival send receipt carries surprise mail bytes.");
            }

            if (FormationReceiptPolicy.Hash(receiverAccount.World!) != fact.AfterReceiverWorldSha256)
                throw new InvalidDataException("Festival player-send receiver world hash differs from replay.");
        }

        _ = FestivalNoticeCatalog.Render(FestivalNoticeCatalog.Require(fact.FestivalTemplateId), fact.SenderActor.Name, fact.TargetActor?.Name);

        var replayedMutation = ApplySenderUse(senderWorld, rule, allItemIds);
        senderAccount.World = senderWorld.ToByteArray();
        if (FormationReceiptPolicy.Hash(senderAccount.World) != fact.AfterSenderWorldSha256 ||
            FormationReceiptPolicy.Hash(senderAccount.PartnerState!) != fact.AfterSenderPartnerSha256)
            throw new InvalidDataException("Festival player-send sender world or partner hash differs from replay.");

        if (allItemIds is not null)
        {
            if (!record.Response.AsSpan().SequenceEqual(replayedMutation.ToByteArray()))
                throw new InvalidDataException("Festival player-send response bytes differ from deterministic replay.");
        }
        else
        {
            var actual = ItemUseMutation.Parser.ParseFrom(record.Response);
            if (actual.ConsumedQuantity != 1 || actual.Replayed || !actual.Rewards.SequenceEqual(replayedMutation.Rewards))
                throw new InvalidDataException("Festival player-send response summary differs from rule.");
        }
    }

    internal static void ValidateCandyOperation(OperationRecord record, string key, ushort command, uint[]? allItemIds = null)
    {
        if (!IsCandyUseReceipt(record)) return;
        if (record.ReceiptFormat != CandyUseReceiptFormat || command != 53 ||
            record.FestivalCandyUseReceipt is not { Quantity: > 0 } fact ||
            record.FestivalSendUseReceipt is not null ||
            record.FestivalSendSupplyPurchase is not null ||
            fact.SourceSha256 != FestivalPlayerSendCatalog.SourceSha256 ||
            !FestivalPlayerSendCatalog.IsCandyItem(fact.ItemDefinitionId) ||
            record.CommittedAtMs <= 0 ||
            record.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Festival candy-use receipt lacks complete source markers.");

        var parts = key.Split('/');
        var request = UseDirectItemRequest.Parser.ParseFrom(fact.Request);
        ValidateWireRequest(request);
        if (parts.Length != 3 ||
            parts[0] != fact.AccountId.ToString(CultureInfo.InvariantCulture) ||
            parts[1] != "53" ||
            parts[2] != Convert.ToHexString(request.OperationId.Span) ||
            request.ItemId != fact.ItemDefinitionId ||
            request.Quantity != fact.Quantity ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request))
            throw new InvalidDataException("Festival candy-use receipt key or request digest mismatch.");

        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)
            ?? throw new InvalidDataException("Festival candy-use before snapshot is null.");
        if (account.AccountId != fact.AccountId || account.World is null)
            throw new InvalidDataException("Festival candy-use owner mismatch.");

        var world = WorldService.ReadSavedWorld(account);
        var replayed = ApplyCandyUseStatic(world, fact.Quantity, allItemIds);
        account.World = world.ToByteArray();
        if (FormationReceiptPolicy.Hash(account.World) != fact.AfterWorldSha256 ||
            FormationReceiptPolicy.Hash(account.PartnerState!) != fact.AfterPartnerSha256)
            throw new InvalidDataException("Festival candy-use world or partner hash differs from replay.");

        if (allItemIds is not null)
        {
            if (!record.Response.AsSpan().SequenceEqual(replayed.ToByteArray()))
                throw new InvalidDataException("Festival candy-use response bytes differ from deterministic replay.");
        }
        else
        {
            var actual = ItemUseMutation.Parser.ParseFrom(record.Response);
            if (actual.ConsumedQuantity != fact.Quantity || actual.Replayed || !actual.Rewards.SequenceEqual(replayed.Rewards))
                throw new InvalidDataException("Festival candy-use response summary differs from rule.");
        }
    }

    private ItemUseMutation ApplySenderUse(EnterWorldResponse world, FestivalSendItemRule rule) =>
        ApplySenderUse(world, rule, _allItemIds);

    private static ItemUseMutation ApplySenderUse(EnterWorldResponse world, FestivalSendItemRule rule, uint[]? allItemIds)
    {
        DebitItem(world, rule.ItemId, 1);
        var mutation = new ItemUseMutation { ConsumedQuantity = 1 };
        foreach (var reward in rule.SenderRewards)
            GrantReward(world, mutation, reward.RewardType, reward.DefinitionId, reward.Quantity);
        ResourceRecovery.AfterMutation(world);
        if (allItemIds is not null)
            ReconcileStatic(mutation, world, allItemIds);
        return mutation;
    }

    private ItemUseMutation ApplyCandyUse(EnterWorldResponse world, uint quantity) =>
        ApplyCandyUseStatic(world, quantity, _allItemIds);

    private static ItemUseMutation ApplyCandyUseStatic(EnterWorldResponse world, uint quantity, uint[]? allItemIds)
    {
        var rule = FestivalPlayerSendCatalog.Shared.CandyUse;
        DebitItem(world, rule.ItemId, quantity);
        var mutation = new ItemUseMutation { ConsumedQuantity = quantity };
        foreach (var reward in rule.RewardsPerCandy)
            GrantReward(world, mutation, reward.RewardType, reward.DefinitionId, checked(reward.Quantity * quantity));
        ResourceRecovery.AfterMutation(world);
        if (allItemIds is not null)
            ReconcileStatic(mutation, world, allItemIds);
        return mutation;
    }

    private static MailEntry AppendSurpriseMail(EnterWorldResponse receiverWorld, FestivalSendItemRule rule, string senderName, ulong createdAtMs)
    {
        var nextMailId = checked(receiverWorld.Mailbox.Baseline.Mails.Select(x => x.MailId).DefaultIfEmpty(0UL).Max() + 1UL);
        var mail = new MailEntry
        {
            MailId = nextMailId,
            Category = MailCategory.System,
            Title = rule.MailTitle,
            Content = string.Format(CultureInfo.InvariantCulture, rule.MailBodyTemplate, senderName),
            CreatedAtMs = createdAtMs,
            ExpiresAtMs = checked(createdAtMs + FestivalPlayerSendCatalog.Shared.MailValidityMs),
            Read = false,
            Claimed = false
        };
        foreach (var attachment in rule.ReceiverMailAttachments)
        {
            mail.Attachments.Add(new MailAttachment
            {
                RewardType = attachment.RewardType,
                DefinitionId = attachment.DefinitionId,
                Quantity = attachment.Quantity
            });
        }
        receiverWorld.Mailbox.Baseline.Mails.Add(mail);
        MailService.ValidateMailbox(receiverWorld.Mailbox);
        return mail.Clone();
    }

    private static void DebitItem(EnterWorldResponse world, uint itemId, uint quantity)
    {
        var stack = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == itemId);
        if (stack is null || stack.Quantity < quantity)
            throw new CommandRejectedException(ResultCode.ItemNotEnough, $"Inventory has fewer {itemId} items than requested ({quantity}).");
        stack.Quantity -= quantity;
        if (stack.Quantity == 0)
            world.Inventory.Baseline.Items.Remove(stack);
    }

    private static void GrantReward(EnterWorldResponse world, ItemUseMutation mutation, uint rewardType, uint definitionId, ulong quantity)
    {
        switch (rewardType)
        {
            case 4:
            {
                var stack = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == definitionId);
                if (stack is null)
                {
                    stack = new ItemStack { ItemId = definitionId };
                    world.Inventory.Baseline.Items.Add(stack);
                }
                stack.Quantity = checked(stack.Quantity + quantity);
                break;
            }
            case 52:
            {
                var coin = world.Wallet.Baseline.Currencies.SingleOrDefault(x => x.CurrencyId == 2);
                if (coin is null)
                {
                    coin = new CurrencyBalance { CurrencyId = 2 };
                    world.Wallet.Baseline.Currencies.Add(coin);
                }
                coin.Balance = checked(coin.Balance + quantity);
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported festival direct-use reward type {rewardType}.");
        }

        var summary = mutation.Rewards.SingleOrDefault(x => x.RewardType == rewardType && x.DefinitionId == definitionId);
        if (summary is null)
        {
            summary = new ItemUseRewardSummary { RewardType = rewardType, DefinitionId = definitionId };
            mutation.Rewards.Add(summary);
        }
        summary.Quantity = checked(summary.Quantity + quantity);
    }

    private void Reconcile(ItemUseMutation result, EnterWorldResponse world) =>
        ReconcileStatic(result, world, _allItemIds);

    private static void ReconcileStatic(ItemUseMutation result, EnterWorldResponse world, uint[] allItemIds)
    {
        var quantities = world.Inventory.Baseline.Items.ToDictionary(x => x.ItemId, x => x.Quantity);
        result.ItemStacks.Clear();
        result.ItemStacks.Add(allItemIds.Select(id => new ItemStack { ItemId = id, Quantity = quantities.GetValueOrDefault(id) }));
        result.CurrencyBalances.Clear();
        result.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(c => c.Clone()));
    }

    private static FestivalSendActorSnapshot CaptureActor(AccountRecord account, EnterWorldResponse world, HeroGrowth growth)
    {
        if (!TryCaptureActor(account, world, growth, out var actor))
            throw new InvalidDataException("Festival player-send role lacks a valid plain role name or protagonist quality.");
        return actor;
    }

    private static bool TryCaptureActor(AccountRecord account, EnterWorldResponse world, HeroGrowth growth, out FestivalSendActorSnapshot actor)
    {
        actor = null!;
        var name = world.Profile.Baseline.Role.Name;
        if (string.IsNullOrWhiteSpace(name)) return false;
        try { AdminNoticeService.Plain(name); }
        catch (ArgumentException) { return false; }

        var protagonist = world.Heroes.SelectMany(b => b.BaselineChunk.Heroes).SingleOrDefault(h => h.HeroInstanceId == 1);
        if (protagonist is null) return false;
        var quality = growth.PartnerBattle.Appearance(protagonist.HeroDefinitionId, protagonist.BreakthroughLevel, protagonist.AscensionLevel).DisplayQuality;
        if (quality == 0) return false;
        actor = new FestivalSendActorSnapshot(account.AccountId, name, quality);
        return true;
    }

    private static int Sample(Func<int, int> draw, int upperBound)
    {
        var value = draw(upperBound);
        if (value < 0 || value >= upperBound)
            throw new InvalidDataException($"Festival RNG draw {value} out of [0, {upperBound}).");
        return value;
    }
}
