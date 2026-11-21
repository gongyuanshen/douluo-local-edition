using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class MailService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = "local-mail-claims-v1";
    private readonly AcquisitionRewards _rewards = new(catalogRoot);

    public MarkMailReadResponse MarkRead(ulong accountId, MarkMailReadRequest request)
    {
        if (request.MailId == 0) throw Reject(ResultCode.BadPayload, "A mail ID is required.");
        return store.Commit(data =>
        {
            var now = clock.GetUtcNow();
            ZeroPurchaseService.SettleDue(data, now);
            var (account, world) = ReadRole(data, accountId);
            ResourceRecovery.Settle(world, now);
            var mail = Find(world, request.MailId);
            RequireVisible(mail, now);
            mail.Read = true;
            account.World = world.ToByteArray();
            return new MarkMailReadResponse { ReadMailId = mail.MailId };
        });
    }

    public ClaimMailResponse Claim(ulong accountId, ClaimMailRequest request)
    {
        RequireOperation(request.OpId);
        if (request.MailId == 0) throw Reject(ResultCode.BadPayload, "A mail ID is required.");
        var key = Key(accountId, CommandId.ClaimMail, request.OpId);
        var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            var now = clock.GetUtcNow();
            ZeroPurchaseService.SettleDue(data, now);
            var (account, world) = ReadRole(data, accountId);
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var prior))
            {
                RequireReceipt(prior, hash);
                var replay = ClaimMailResponse.Parser.ParseFrom(prior.Response);
                if (replay.MailId != request.MailId || replay.OpId != request.OpId || replay.Grant is null)
                    throw new InvalidDataException("The committed mail receipt has a different identity or missing grant.");
                VerifySource(data, accountId, prior, world, [request.MailId]);
                _rewards.Reconcile(replay.Grant, world);
                replay.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            var mail = Find(world, request.MailId);
            RequireVisible(mail, now);
            if (mail.Claimed) throw Reject(ResultCode.MailAlreadyClaimed, "Mail attachments have already been claimed.");
            if (mail.Attachments.Count == 0) throw Reject(ResultCode.MailRewardInvalid, "This mail has no claimable attachments.");
            var rewards = MapRewards(data,accountId,[mail]);
            var source = SourceHash([mail]);
            var principal = CaptureZeroPurchase(data, account, world, request.ToByteArray(), [mail.MailId], [mail.MailId]);
            var result = new ClaimMailResponse { OpId = request.OpId, MailId = mail.MailId, Grant = Grant(account,world,now,rewards) };
            mail.Read = true; mail.Claimed = true;
            account.World = world.ToByteArray();
            Save(data, key, hash, source, result, now, principal);
            return result;
        });
    }

    public ClaimAllMailResponse ClaimAll(ulong accountId, ClaimAllMailRequest request)
    {
        RequireOperation(request.OpId);
        var key = Key(accountId, CommandId.ClaimAllMail, request.OpId);
        var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            var now = clock.GetUtcNow();
            ZeroPurchaseService.SettleDue(data, now);
            var (account, world) = ReadRole(data, accountId);
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var prior))
            {
                RequireReceipt(prior, hash);
                var replay = ClaimAllMailResponse.Parser.ParseFrom(prior.Response);
                if (replay.OpId != request.OpId || replay.Grant is null || replay.AllVisibleClaimed || replay.AllVisibleRead)
                    throw new InvalidDataException("The committed explicit-ID mail receipt has an invalid identity or mode.");
                VerifySource(data, accountId, prior, world, replay.ReadMailIds);
                _rewards.Reconcile(replay.Grant, world);
                replay.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            var ms = checked((ulong)now.ToUnixTimeMilliseconds());
            // Original mail visibility includes the exact expiry millisecond. Expired records stay in the save for receipts.
            var visible = world.Mailbox.Baseline.Mails.Where(mail => mail.CreatedAtMs <= ms && mail.ExpiresAtMs >= ms).ToArray();
            if (visible.Length == 0) throw Reject(ResultCode.MailNotFound, "There are no visible mails to read or claim.");
            var selected = visible.Where(mail => !mail.Read || !mail.Claimed && mail.Attachments.Count != 0).ToArray();
            if (selected.Length == 0) throw Reject(ResultCode.MailAlreadyClaimed, "All visible mails are already read and their attachments claimed.");
            var claimable = selected.Where(mail => !mail.Claimed && mail.Attachments.Count != 0).ToArray();
            var rewards = MapRewards(data,accountId,claimable);
            var source = SourceHash(selected);
            var principal = CaptureZeroPurchase(data, account, world, request.ToByteArray(), selected.Select(row => row.MailId).ToArray(), claimable.Select(row => row.MailId).ToArray());
            var result = new ClaimAllMailResponse { OpId = request.OpId, Grant = Grant(account,world,now,rewards) };
            result.ReadMailIds.Add(selected.Select(mail => mail.MailId));
            result.ClaimedMailIds.Add(claimable.Select(mail => mail.MailId));
            foreach (var mail in selected) mail.Read = true;
            foreach (var mail in claimable) mail.Claimed = true;
            account.World = world.ToByteArray();
            Save(data, key, hash, source, result, now, principal);
            return result;
        });
    }

    private ResourceRewardSummary[] MapRewards(SaveData data,ulong accountId,IEnumerable<MailEntry> mails)
    {
        var selected=mails.ToArray();
        foreach(var mail in selected.Where(x=>x.Attachments.Any(a=>a.RewardType==81)))MineService.RequireMineMail(data,accountId,mail);
        VerifyProtectedActivityMail(data, accountId, selected);
        var rows = selected.SelectMany(mail => mail.Attachments).Select(attachment =>
        {
            // Mail attachments require a nonzero display identity in the original client;
            // currency grants use canonical definition 0 after the explicit display-to-wallet mapping.
            var isCurrency = attachment.RewardType is 5 or 8 or 52 or 58 or 59 or 60 or 61 or 62 or 72 or 81 or 84 or 86 or 95;
            var displayId = attachment.RewardType switch
            {
                5 => 50009u, 8 => 50010u, 52 => 50001u, 58 => 50003u, 59 => 50006u, 60 => 50005u, 61 => 50004u, 62 => 50007u, 84 => 50028u,
                72 => 50019u, 81 => 50025u, 86 => HorseRacingService.TicketMailDefinition, 95 => 50038u, _ => 0u
            };
            if (isCurrency && attachment.DefinitionId != displayId)
                throw Reject(ResultCode.MailRewardInvalid, $"Mail currency {attachment.RewardType}/{attachment.DefinitionId} has no published display mapping.");
            return new ResourceRewardSummary { RewardType = attachment.RewardType,
                DefinitionId = isCurrency ? 0 : attachment.DefinitionId, Quantity = attachment.Quantity };
        }).ToArray();
        _rewards.Validate(rows.Where(x=>x.RewardType!=81));
        return rows;
    }

    private ResourceGrantCommit Grant(AccountRecord account,EnterWorldResponse world,DateTimeOffset now,ResourceRewardSummary[] rows)
    {
        // Only MapRewards with the actual protected Mine weekly mail can authorize currency81.
        foreach(var reward in rows.Where(x=>x.RewardType==81))
        {
            var balance=world.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==81);
            if(balance is null){balance=new DLHH.Protocol.Wallet.V1.CurrencyBalance{CurrencyId=81};world.Wallet.Baseline.Currencies.Add(balance);}
            balance.Balance=checked(balance.Balance+reward.Quantity);
        }
        var result=_rewards.Grant(account,world,now,rows.Where(x=>x.RewardType!=81));
        result.Rewards.Clear();result.Rewards.Add(rows.Select(x=>x.Clone()));return result;
    }

    public static void ValidateMailbox(MailDomainBlock block)
    {
        var baseline = block.Baseline;
        if (baseline.ChunkIndex != 0 || baseline.ChunkCount != 1 || baseline.Mails.Select(mail => mail.MailId).Distinct().Count() != baseline.Mails.Count)
            throw new InvalidDataException("The saved mailbox has invalid chunk cursors or duplicate mail IDs.");
        foreach (var mail in baseline.Mails)
            if (mail.MailId == 0 || mail.Category is < MailCategory.System or > MailCategory.Social || string.IsNullOrWhiteSpace(mail.Title) ||
                string.IsNullOrWhiteSpace(mail.Content) || mail.CreatedAtMs == 0 || mail.ExpiresAtMs < mail.CreatedAtMs || mail.Claimed && !mail.Read ||
                (mail.Action is < MailAction.Unspecified or > MailAction.Arena && (int)mail.Action != SoulBoneRobWireSchema.VictimMailAction) ||
                mail.Attachments.Any(row => row.RewardType is 0 or > int.MaxValue || row.DefinitionId is 0 or > int.MaxValue || row.Quantity is 0 or > int.MaxValue))
                throw new InvalidDataException($"Saved mail {mail.MailId} violates the original client entity/attachment contract.");
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        if (operation.MailRuleVersion is null && operation.MailSourceSha256 is null) return;
        if (operation.MailRuleVersion != Version || operation.MailSourceSha256 is not { Length: 64 } || !operation.MailSourceSha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("A mail receipt has an unknown rule or invalid frozen attachment source hash.");
    }
    private static void RequireReceipt(OperationRecord operation, string requestHash)
    {
        ValidateOperationSource(operation);
        if (operation.MailRuleVersion is null) throw new InvalidDataException("A committed mail operation has no source receipt.");
        if (operation.RequestSha256 != requestHash) throw Reject(ResultCode.RequestConflict, "Mail operation ID was already committed with different parameters.");
    }
    private static void VerifySource(SaveData data, ulong accountId, OperationRecord operation, EnterWorldResponse world, IEnumerable<ulong> ids)
    {
        var mails = ids.Select(id => Find(world, id)).ToArray();
        VerifyProtectedActivityMail(data, accountId, mails);
        if (SourceHash(mails) != operation.MailSourceSha256)
            throw new InvalidDataException("The mail content or attachments differ from the frozen committed source.");
    }
    private static void VerifyProtectedActivityMail(SaveData data, ulong accountId, IEnumerable<MailEntry> mails)
    {
        foreach (var mail in mails)
        {
            if (ZeroPurchaseService.IsPrincipalMail(data, mail))
                ZeroPurchaseService.RequirePrincipalMail(data, accountId, mail);
            if (DragonLegendWeekMailService.IsWeekMail(data, accountId, mail))
                DragonLegendWeekMailService.RequireMail(data, accountId, mail);
            if (GroupDupWeekMailService.IsWeekMail(data, mail))
                GroupDupWeekMailService.RequireMail(data, accountId, mail);
            if (ArenaService.IsPeakRoadMail(data, mail))
                ArenaService.RequirePeakRoadMail(data, accountId, mail);
            if (FunAnswerService.IsQuizMail(data, mail))
                FunAnswerService.RequireQuizMail(data, accountId, mail);
            if (HorseRacingService.IsRewardMail(data, mail))
                HorseRacingService.RequireMail(data, accountId, mail);
            if (SoulBoneRobService.IsPvpVictimMail(data, mail))
                SoulBoneRobService.RequirePvpVictimMail(data, accountId, mail);
            if (FestivalPlayerSendService.IsSurpriseMail(data, mail))
                FestivalPlayerSendService.RequireSurpriseMail(data, accountId, mail);
        }
    }

    public string CurrentMailboxDigest(ulong accountId) => store.ReadActivityProjection(data =>
    {
        var account = WorldService.RequireAccount(data, accountId);
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "Mailbox observation requires an existing role.");
        return FormationReceiptPolicy.Hash(WorldService.ReadSavedWorld(account).Mailbox.ToByteArray());
    });

    public (MailboxChangedPush? Push, string Digest) ObserveMailboxChange(ulong accountId, string previousDigest) =>
        store.ReadActivityProjection<(MailboxChangedPush? Push, string Digest)>(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            if (account.World is null) throw Reject(ResultCode.RoleRequired, "Mailbox observation requires an existing role.");
            var mailbox = WorldService.ReadSavedWorld(account).Mailbox;
            var digest = FormationReceiptPolicy.Hash(mailbox.ToByteArray());
            if (digest == previousDigest)
                return (null, digest);
            return (new MailboxChangedPush { Mailbox = mailbox.Clone() }, digest);
        });
    private static string SourceHash(IEnumerable<MailEntry> mails)
    {
        var snapshot = new MailboxBaseline { ChunkCount = 1 };
        foreach (var mail in mails.OrderBy(mail => mail.MailId))
        {
            var immutable = mail.Clone(); immutable.Read = false; immutable.Claimed = false;
            snapshot.Mails.Add(immutable);
        }
        return Hash(snapshot.ToByteArray());
    }
    private static void Save(SaveData data, string key, string requestHash, string sourceHash, IMessage response, DateTimeOffset now, ZeroPurchaseMailClaim? principal)
    {
        if (principal is not null)
        {
            var account = WorldService.RequireAccount(data, ZeroPurchaseService.Before(principal.BeforeAccount).AccountId);
            principal = principal with { AfterAccountSha256 = Hash(JsonSerializer.SerializeToUtf8Bytes(account)) };
        }
        var record = new OperationRecord { RequestSha256 = requestHash, Response = response.ToByteArray(),
            CommittedAtMs = now.ToUnixTimeMilliseconds(), MailRuleVersion = Version, MailSourceSha256 = sourceHash,
            ZeroPurchaseMailClaim = principal, ReceiptFormat = principal is null ? null : ZeroPurchaseService.ClaimFormat };
        data.Operations.Add(key, record);
        if (principal is not null) FormationReceiptPolicy.AddCurrent(data, key, record);
    }

    private static ZeroPurchaseMailClaim? CaptureZeroPurchase(SaveData data, AccountRecord account, EnterWorldResponse world, byte[] request, ulong[] read, ulong[] claimed)
    {
        if (!claimed.Any(id => ZeroPurchaseService.IsPrincipalMail(data, Find(world, id)))) return null;
        var audit = data.FormationReceiptAudit!;
        return new(ZeroPurchaseCatalog.SourceSha256, ZeroPurchaseService.Snapshot(account, world), request, read, claimed,
            audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), "");
    }

    internal static void ValidateZeroPurchaseOperation(OperationRecord record, string key, ushort command)
    {
        var fact = record.ZeroPurchaseMailClaim;
        if (record.ReceiptFormat != ZeroPurchaseService.ClaimFormat || command is not (123 or 157) || fact is null ||
            record.ZeroPurchaseTransaction is not null || record.ZeroPurchaseEvent is not null || fact.SourceSha256 != ZeroPurchaseCatalog.SourceSha256 ||
            fact.BeforeAccount is not { Length: > 0 } || fact.Request is not { Length: > 0 } || fact.ReadIds is not { Length: > 0 } || fact.ClaimedIds is not { Length: > 0 } ||
            fact.ReadIds.Distinct().Count() != fact.ReadIds.Length || fact.ClaimedIds.Distinct().Count() != fact.ClaimedIds.Length ||
            fact.ClaimedIds.Except(fact.ReadIds).Any() || record.MailRuleVersion != Version || record.MailSourceSha256 is not { Length: 64 } ||
            fact.AfterAccountSha256 is not { Length: 64 } || !fact.AfterAccountSha256.All(char.IsAsciiHexDigit) ||
            record.RequestSha256 != Hash(fact.Request)) throw new InvalidDataException("Zero-purchase principal claim lost its real source/owner/request context.");
        var account = ZeroPurchaseService.Before(fact.BeforeAccount);
        ByteString op;
        byte[] canonical;
        if (command == 123)
        {
            var request = ClaimMailRequest.Parser.ParseFrom(fact.Request);
            op = request.OpId;
            canonical = new ClaimMailRequest { OpId = op, MailId = request.MailId }.ToByteArray();
            var result = ClaimMailResponse.Parser.ParseFrom(record.Response);
            if (!fact.ReadIds.SequenceEqual([request.MailId]) || !fact.ClaimedIds.SequenceEqual([request.MailId]) || result.OpId != op || result.MailId != request.MailId || result.Replayed || result.Grant is null)
                throw new InvalidDataException("Zero-purchase123 principal claim identity or mode changed.");
        }
        else
        {
            var request = ClaimAllMailRequest.Parser.ParseFrom(fact.Request);
            op = request.OpId;
            canonical = new ClaimAllMailRequest { OpId = op }.ToByteArray();
            var result = ClaimAllMailResponse.Parser.ParseFrom(record.Response);
            if (result.OpId != op || !result.ReadMailIds.SequenceEqual(fact.ReadIds) || !result.ClaimedMailIds.SequenceEqual(fact.ClaimedIds) ||
                result.Replayed || result.AllVisibleClaimed || result.AllVisibleRead || result.Grant is null)
                throw new InvalidDataException("Zero-purchase157 principal claim explicit source ids or mode changed.");
        }
        if (op.Length != 16 || key != FormattableString.Invariant($"{account.AccountId}/{command}/{Convert.ToHexString(op.Span)}") || !fact.Request.AsSpan().SequenceEqual(canonical))
            throw new InvalidDataException("Zero-purchase principal claim original UUID/request wire changed.");
    }

    public void ValidateZeroPurchaseSourceReceipts(SaveData data)
    {
        foreach (var entry in data.FormationReceiptAudit?.CurrentReceipts ?? [])
        {
            var record = data.Operations[entry.OperationKey];
            if (record.ZeroPurchaseMailClaim is not { } fact) continue;
            ValidateZeroPurchaseOperation(record, entry.OperationKey, entry.Command);
            var account = ZeroPurchaseService.Before(fact.BeforeAccount);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
            MailEntry[] selected;
            MailEntry[] claimed;
            if (entry.Command == 123)
            {
                var request = ClaimMailRequest.Parser.ParseFrom(fact.Request);
                var mail = Find(world, request.MailId);
                RequireVisible(mail, now);
                if (mail.Claimed || mail.Attachments.Count == 0) throw new InvalidDataException("Zero-purchase123 replay input is already claimed or empty.");
                selected = claimed = [mail];
            }
            else
            {
                var at = checked((ulong)record.CommittedAtMs);
                var visible = world.Mailbox.Baseline.Mails.Where(mail => mail.CreatedAtMs <= at && mail.ExpiresAtMs >= at);
                selected = visible.Where(mail => !mail.Read || !mail.Claimed && mail.Attachments.Count != 0).ToArray();
                claimed = selected.Where(mail => !mail.Claimed && mail.Attachments.Count != 0).ToArray();
            }
            if (!selected.Select(row => row.MailId).SequenceEqual(fact.ReadIds) || !claimed.Select(row => row.MailId).SequenceEqual(fact.ClaimedIds) ||
                SourceHash(selected) != record.MailSourceSha256 || !claimed.Any(mail => ZeroPurchaseService.IsPrincipalMail(data, mail)))
                throw new InvalidDataException("Zero-purchase claim input changed its complete original selected mail source.");
            var grant = Grant(account, world, now, MapRewards(data, account.AccountId, claimed));
            IMessage expected;
            if (entry.Command == 123)
                expected = new ClaimMailResponse { OpId = ClaimMailRequest.Parser.ParseFrom(fact.Request).OpId, MailId = selected[0].MailId, Grant = grant };
            else
            {
                var result = new ClaimAllMailResponse { OpId = ClaimAllMailRequest.Parser.ParseFrom(fact.Request).OpId, Grant = grant };
                result.ReadMailIds.Add(fact.ReadIds);
                result.ClaimedMailIds.Add(fact.ClaimedIds);
                expected = result;
            }
            if (!expected.ToByteArray().AsSpan().SequenceEqual(record.Response))
                throw new InvalidDataException("Zero-purchase original mail claim cannot reconstruct its complete real wallet/Grant transition.");
            foreach (var mail in selected) mail.Read = true;
            foreach (var mail in claimed) mail.Claimed = true;
            account.World = world.ToByteArray();
            if (Hash(JsonSerializer.SerializeToUtf8Bytes(account)) != fact.AfterAccountSha256)
                throw new InvalidDataException("Zero-purchase claim cannot reconstruct its complete actual account transition.");
        }
    }
    private static (AccountRecord Account, EnterWorldResponse World) ReadRole(SaveData data, ulong id)
    {
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == id)
            ?? throw Reject(ResultCode.InvalidCredentials, "The mail owner account does not exist.");
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "Mail operations require an existing role.");
        return (account, EnterWorldResponse.Parser.ParseFrom(account.World));
    }
    private static MailEntry Find(EnterWorldResponse world, ulong id) => world.Mailbox.Baseline.Mails.SingleOrDefault(mail => mail.MailId == id)
        ?? throw Reject(ResultCode.MailNotFound, "This account does not own the requested mail.");
    private static void RequireVisible(MailEntry mail, DateTimeOffset now)
    {
        var ms = checked((ulong)now.ToUnixTimeMilliseconds());
        if (ms < mail.CreatedAtMs) throw Reject(ResultCode.MailNotFound, "The requested mail is not available yet.");
        if (ms > mail.ExpiresAtMs) throw Reject(ResultCode.MailExpired, "The requested mail has expired.");
    }
    private static void RequireOperation(ByteString id) { if (id.Length != 16) throw Reject(ResultCode.BadPayload, "Mail claim requires a 16-byte operation ID."); }
    private static string Key(ulong account, CommandId command, ByteString operation) => $"{account}/{(uint)command}/{Convert.ToHexString(operation.Span)}";
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
