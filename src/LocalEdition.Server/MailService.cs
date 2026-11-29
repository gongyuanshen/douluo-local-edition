using System.Globalization;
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
        AccountRecord? candidate = null;
        long provenReadyMs = 0;
        return store.ResolveNoOpOrCommit(data =>
        {
            var now = clock.GetUtcNow();
            // The gate already matched the first sample to this exact published Ready.
            if (now.ToUnixTimeMilliseconds() != provenReadyMs) return null;
            var world = WorldService.ReadSavedWorldDomains(candidate!.World!,
                [EnterWorldResponse.ReadyFieldNumber, EnterWorldResponse.WalletFieldNumber, EnterWorldResponse.MailboxFieldNumber]);
            var mail = world.Mailbox.Baseline.Mails.SingleOrDefault(row => row.MailId == request.MailId);
            if (mail is not { Read: true } || ZeroPurchaseService.HasDue(data, now) || ResourceRecovery.Settle(world, now)) return null;
            RequireVisible(mail, now);
            return new MarkMailReadResponse { ReadMailId = mail.MailId };
        }, data =>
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
        }, canTryNoOp: data =>
        {
            provenReadyMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            candidate = data.Accounts.SingleOrDefault(row => row.AccountId == accountId);
            return provenReadyMs > 0 && candidate is { World: not null } &&
                WorldService.ReadSavedRoleHeader(candidate).Ready.ServerTimeMs == (ulong)provenReadyMs;
        });
    }

    public ClaimMailResponse Claim(ulong accountId, ClaimMailRequest request)
    {
        RequireOperation(request.OpId);
        if (request.MailId == 0) throw Reject(ResultCode.BadPayload, "A mail ID is required.");
        var key = Key(accountId, CommandId.ClaimMail, request.OpId);
        var hash = Hash(request.ToByteArray());
        ClaimMailResponse Replay(SaveData data, EnterWorldResponse world, OperationRecord prior, bool builtInOnly)
        {
            RequireReceipt(prior, hash);
            var replay = ClaimMailResponse.Parser.ParseFrom(prior.Response);
            if (replay.MailId != request.MailId || replay.OpId != request.OpId || replay.Grant is null)
                throw new InvalidDataException("The committed mail receipt has a different identity or missing grant.");
            VerifySource(data, accountId, prior, world, [request.MailId], builtInOnly);
            _rewards.Reconcile(replay.Grant, world);
            replay.Replayed = true;
            return replay;
        }
        return CommitClaim(accountId, key, Replay, data =>
        {
            var now = clock.GetUtcNow();
            ZeroPurchaseService.SettleDue(data, now);
            var (account, world) = ReadRole(data, accountId);
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var prior))
            {
                var replay = Replay(data, world, prior, builtInOnly: false);
                account.World = world.ToByteArray();
                return replay;
            }
            var mail = Find(world, request.MailId);
            RequireVisible(mail, now);
            if (mail.Claimed) throw Reject(ResultCode.MailAlreadyClaimed, "Mail attachments have already been claimed.");
            if (mail.Attachments.Count == 0) throw Reject(ResultCode.MailRewardInvalid, "This mail has no claimable attachments.");
            var (rewards, hasPrincipal) = MapRewards(data, accountId, [mail]);
            var source = SourceHash([mail]);
            var principal = hasPrincipal ? CaptureZeroPurchase(data, account, world, request.ToByteArray(), [mail.MailId], [mail.MailId]) : null;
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
        ClaimAllMailResponse Replay(SaveData data, EnterWorldResponse world, OperationRecord prior, bool builtInOnly)
        {
            RequireReceipt(prior, hash);
            var replay = ClaimAllMailResponse.Parser.ParseFrom(prior.Response);
            if (replay.OpId != request.OpId || replay.Grant is null || replay.AllVisibleClaimed || replay.AllVisibleRead)
                throw new InvalidDataException("The committed explicit-ID mail receipt has an invalid identity or mode.");
            VerifySource(data, accountId, prior, world, replay.ReadMailIds, builtInOnly);
            _rewards.Reconcile(replay.Grant, world);
            replay.Replayed = true;
            return replay;
        }
        return CommitClaim(accountId, key, Replay, data =>
        {
            var now = clock.GetUtcNow();
            ZeroPurchaseService.SettleDue(data, now);
            var (account, world) = ReadRole(data, accountId);
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var prior))
            {
                var replay = Replay(data, world, prior, builtInOnly: false);
                account.World = world.ToByteArray();
                return replay;
            }
            var (hasVisibleMail, selected, claimable) = SelectClaimAll(world, now);
            if (!hasVisibleMail) throw Reject(ResultCode.MailNotFound, "There are no visible mails to read or claim.");
            if (selected.Length == 0) throw Reject(ResultCode.MailAlreadyClaimed, "All visible mails are already read and their attachments claimed.");
            var (rewards, hasPrincipal) = MapRewards(data, accountId, claimable);
            var source = SourceHash(selected);
            var principal = hasPrincipal ? CaptureZeroPurchase(data, account, world, request.ToByteArray(), selected.Select(row => row.MailId).ToArray(), claimable.Select(row => row.MailId).ToArray()) : null;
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

    private T CommitClaim<T>(ulong accountId, string key, Func<SaveData, EnterWorldResponse, OperationRecord, bool, T> replay,
        Func<SaveData, T> commit) where T : class
    {
        AccountRecord? candidate = null;
        OperationRecord? accepted = null;
        long provenReadyMs = 0;
        return store.ResolveNoOpOrCommit(data =>
        {
            var now = clock.GetUtcNow();
            if (now.ToUnixTimeMilliseconds() != provenReadyMs) return null;
            var world = WorldService.ReadSavedWorldDomains(candidate!.World!,
                [EnterWorldResponse.ReadyFieldNumber, EnterWorldResponse.WalletFieldNumber, EnterWorldResponse.MailboxFieldNumber,
                 EnterWorldResponse.InventoryFieldNumber, EnterWorldResponse.HeroesFieldNumber, EnterWorldResponse.EquipmentFieldNumber,
                 EnterWorldResponse.SoulBonesFieldNumber]);
            if (ZeroPurchaseService.HasDue(data, now) || ResourceRecovery.Settle(world, now)) return null;
            // External verifiers historically receive a discardable transaction draft, not the published root.
            lock (ExtraProtectedMailVerifiers)
                if (ExtraProtectedMailVerifiers.Count != 0) return null;
            return replay(data, world, accepted!, true);
        }, commit, canTryNoOp: data =>
        {
            if (!data.Operations.TryGetValue(key, out accepted)) return false;
            candidate = data.Accounts.SingleOrDefault(row => row.AccountId == accountId);
            provenReadyMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            return provenReadyMs > 0 && candidate is { World: not null } &&
                WorldService.ReadSavedRoleHeader(candidate).Ready.ServerTimeMs == (ulong)provenReadyMs;
        });
    }

    private static (bool HasVisibleMail, MailEntry[] Selected, MailEntry[] Claimable) SelectClaimAll(EnterWorldResponse world, DateTimeOffset now)
    {
        var at = checked((ulong)now.ToUnixTimeMilliseconds());
        // Private letters are never part of reward collection; reward mail is visible through its exact expiry millisecond.
        var hasVisibleMail = false;
        var selected = new List<MailEntry>();
        var claimable = new List<MailEntry>();
        foreach (var mail in world.Mailbox.Baseline.Mails)
        {
            if (mail.CreatedAtMs > at || mail.ExpiresAtMs < at || SocialMailService.Sender(mail) != 0) continue;
            hasVisibleMail = true;
            var hasReward = !mail.Claimed && mail.Attachments.Count != 0;
            if (!mail.Read || hasReward) selected.Add(mail);
            if (hasReward) claimable.Add(mail);
        }
        return (hasVisibleMail, selected.ToArray(), claimable.ToArray());
    }

    private (ResourceRewardSummary[] Rewards, bool HasPrincipal) MapRewards(SaveData data, ulong accountId, MailEntry[] selected, MailSourceBatch? sources = null)
    {
        sources ??= new MailSourceBatch(data);
        foreach (var mail in selected.Where(x => x.Attachments.Any(a => a.RewardType == 81))) sources.Mine(accountId, mail);
        var hasPrincipal = VerifyProtectedActivityMail(data, accountId, selected, sources);
        var rows = selected.SelectMany(mail => mail.Attachments).Select(attachment =>
        {
            // Mail attachments require a nonzero display identity in the original client;
            // currency grants use canonical definition 0 after the explicit display-to-wallet mapping.
            var isCurrency = attachment.RewardType is 5 or 8 or 52 or 58 or 59 or 60 or 61 or 62 or 65 or 72 or 81 or 84 or 85 or 86 or 95;
            var displayId = CurrencyDisplayDefinitionId(attachment.RewardType);
            if (isCurrency && attachment.DefinitionId != displayId)
                throw Reject(ResultCode.MailRewardInvalid, $"Mail currency {attachment.RewardType}/{attachment.DefinitionId} has no published display mapping.");
            return new ResourceRewardSummary { RewardType = attachment.RewardType,
                DefinitionId = isCurrency ? 0 : attachment.DefinitionId, Quantity = attachment.Quantity };
        }).ToArray();
        _rewards.Validate(rows.Where(x=>x.RewardType!=81));
        return (rows, hasPrincipal);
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

    public static void ValidateMailbox(MailDomainBlock block) => _ = ValidateMailboxAndHighestId(block);

    internal static ulong ValidateMailboxAndHighestId(MailDomainBlock block)
    {
        var baseline = block.Baseline;
        const string invalidMailbox = "The saved mailbox has invalid chunk cursors or duplicate mail IDs.";
        if (baseline.ChunkIndex != 0 || baseline.ChunkCount != 1) throw new InvalidDataException(invalidMailbox);
        var seen = new HashSet<ulong>(baseline.Mails.Count);
        ulong maxId = 0;
        MailEntry? invalid = null;
        foreach (var mail in baseline.Mails)
        {
            if (!seen.Add(mail.MailId)) throw new InvalidDataException(invalidMailbox);
            maxId = Math.Max(maxId, mail.MailId);
            // Duplicate identities took precedence over entity validation before these passes were combined.
            if (invalid is null && IsInvalidMail(mail)) invalid = mail;
        }
        if (invalid is not null) throw InvalidMail(invalid);
        return maxId;
    }

    internal static void ValidateAppendedMail(MailEntry mail)
    {
        if (IsInvalidMail(mail)) throw InvalidMail(mail);
    }

    private static bool IsInvalidMail(MailEntry mail) =>
        mail.MailId == 0 || mail.Category is < MailCategory.System or > MailCategory.Social || string.IsNullOrWhiteSpace(mail.Title) ||
        string.IsNullOrWhiteSpace(mail.Content) || mail.CreatedAtMs == 0 || mail.ExpiresAtMs < mail.CreatedAtMs || mail.Claimed && !mail.Read ||
        (mail.Action is < MailAction.Unspecified or > MailAction.Arena && (int)mail.Action != SoulBoneRobWireSchema.VictimMailAction) ||
        mail.Attachments.Any(row => row.RewardType is 0 or > int.MaxValue || row.DefinitionId is 0 or > int.MaxValue || row.Quantity is 0 or > int.MaxValue);

    private static InvalidDataException InvalidMail(MailEntry mail) =>
        new($"Saved mail {mail.MailId} violates the original client entity/attachment contract.");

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
    private static void VerifySource(SaveData data, ulong accountId, OperationRecord operation, EnterWorldResponse world, IList<ulong> ids, bool builtInOnly)
    {
        MailEntry[] mails;
        if (ids.Count <= 1) mails = ids.Select(id => Find(world, id)).ToArray();
        else
        {
            var wanted = ids.ToHashSet();
            var byId = world.Mailbox.Baseline.Mails.Where(mail => wanted.Contains(mail.MailId)).ToLookup(mail => mail.MailId);
            mails = ids.Select(id => byId[id].SingleOrDefault(_ => true)
                ?? throw Reject(ResultCode.MailNotFound, "This account does not own the requested mail.")).ToArray();
        }
        VerifyProtectedActivityMail(data, accountId, mails, new MailSourceBatch(data), builtInOnly);
        if (SourceHash(mails) != operation.MailSourceSha256)
            throw new InvalidDataException("The mail content or attachments differ from the frozen committed source.");
    }
    public static uint CurrencyDisplayDefinitionId(uint rewardType) => rewardType switch
    {
        5 => 50009u, 8 => 50010u, 52 => 50001u, 58 => 50003u, 59 => 50006u, 60 => 50005u, 61 => 50004u, 62 => 50007u,
        65 => 50016u, 72 => 50019u, 81 => 50025u, 84 => 50028u, 85 => 50029u,
        86 => HorseRacingService.TicketMailDefinition, 95 => 50038u, _ => 0u
    };

    private static readonly List<Action<SaveData, ulong, MailEntry>> ExtraProtectedMailVerifiers = [];

    public static void RegisterProtectedMailVerifier(Action<SaveData, ulong, MailEntry> verifier)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        lock (ExtraProtectedMailVerifiers)
        {
            if (!ExtraProtectedMailVerifiers.Contains(verifier))
                ExtraProtectedMailVerifiers.Add(verifier);
        }
    }

    internal static Action<ulong, MailEntry> IndexedVerifier<TKey, TSource>(Func<ILookup<TKey, TSource>?> build,
        Func<ulong, MailEntry, TKey> key, Predicate<MailEntry> requiresSource, Action validateAuthority,
        Action<ulong, MailEntry, TSource?> verify) where TSource : class
    {
        var index = build();
        var validated = false;
        return (owner, mail) =>
        {
            var matches = index?[key(owner, mail)];
            if (!requiresSource(mail) && (matches is null || !matches.Any())) return;
            if (!validated)
            {
                validateAuthority();
                validated = true;
            }
            verify(owner, mail, matches?.SingleOrDefault());
        };
    }

    // One batch owns one unchanged draft/source snapshot; nothing survives a store transaction or startup replay.
    private sealed class MailSourceBatch(SaveData data)
    {
        private ILookup<ulong, KeyValuePair<string, OperationRecord>>? _principal;
        private ILookup<ulong, SoulBoneRobPvpEvidence>? _pvp;
        private ILookup<(ulong Owner, ulong MailId), CrossDragonLegendMirrorReceipt>? _crossWeek;
        private ILookup<(ulong? Receiver, ulong? MailId), FestivalSendUseReceipt>? _surprise;
        private ILookup<(string Owner, ulong MailId), (string Feature, MailEntry Mail)>? _p3c;
        private Action<ulong, MailEntry>? _dragon, _groupDup, _peakRoad, _quiz, _horse, _mine;
        private bool _currentValidated;
        private bool _festivalValidated;

        public ILookup<ulong, KeyValuePair<string, OperationRecord>> Principal => _principal ??= ZeroPurchaseService.IndexPrincipalMailSources(data);
        public ILookup<ulong, SoulBoneRobPvpEvidence> Pvp => _pvp ??= SoulBoneRobService.IndexPvpVictimMailSources(data);
        public ILookup<(ulong Owner, ulong MailId), CrossDragonLegendMirrorReceipt> CrossWeek => _crossWeek ??= CrossDragonLegendService.IndexWeekMailSources(data);
        public ILookup<(ulong? Receiver, ulong? MailId), FestivalSendUseReceipt> Surprise => _surprise ??= FestivalPlayerSendService.IndexSurpriseMailSources(data);
        public ILookup<(string Owner, ulong MailId), (string Feature, MailEntry Mail)> P3c => _p3c ??= P3cMultiZoneHost.IndexProtectedMailSources(data);
        public Action<ulong, MailEntry> Dragon => _dragon ??= DragonLegendWeekMailService.CreateMailVerifier(data);
        public Action<ulong, MailEntry> GroupDup => _groupDup ??= GroupDupWeekMailService.CreateMailVerifier(data);
        public Action<ulong, MailEntry> PeakRoad => _peakRoad ??= ArenaService.CreatePeakRoadMailVerifier(data, RequireCurrent);
        public Action<ulong, MailEntry> Quiz => _quiz ??= FunAnswerService.CreateMailVerifier(data);
        public Action<ulong, MailEntry> Horse => _horse ??= HorseRacingService.CreateMailVerifier(data);
        public Action<ulong, MailEntry> Mine => _mine ??= MineService.CreateMailVerifier(data);

        public void RequireCurrent()
        {
            if (_currentValidated) return;
            FormationReceiptPolicy.RequireCurrent(data);
            _currentValidated = true;
        }

        public void RequireFestival()
        {
            if (_festivalValidated) return;
            RequireCurrent();
            FestivalPlayerSendMigration.RequireActivated(data);
            _festivalValidated = true;
        }
    }

    private static bool VerifyProtectedActivityMail(SaveData data, ulong accountId, IEnumerable<MailEntry> mails, MailSourceBatch sources, bool builtInOnly = false)
    {
        Action<SaveData, ulong, MailEntry>[] extra = [];
        if (!builtInOnly)
            lock (ExtraProtectedMailVerifiers)
                extra = ExtraProtectedMailVerifiers.ToArray();

        var hasPrincipal = false;
        var owner = accountId.ToString(CultureInfo.InvariantCulture);
        foreach (var mail in mails)
        {
            OperatorMailService.RequireSource(data, accountId, mail);
            if (sources.Principal.Contains(mail.MailId))
            {
                ZeroPurchaseService.VerifyPrincipalMail(accountId, mail, sources.Principal[mail.MailId]);
                hasPrincipal = true;
            }
            var ownerMail = (accountId, mail.MailId);
            var isCrossWeek = sources.CrossWeek.Contains(ownerMail);
            if (!isCrossWeek) sources.Dragon(accountId, mail);
            sources.GroupDup(accountId, mail);
            sources.PeakRoad(accountId, mail);
            sources.Quiz(accountId, mail);
            sources.Horse(accountId, mail);
            if (SoulBoneRobService.HasPvpVictimMailAction(mail) || data.SoulBoneRob?.PvpActivation is not null && sources.Pvp.Contains(mail.MailId))
            {
                sources.RequireCurrent();
                SoulBoneRobService.VerifyPvpVictimMail(accountId, mail, sources.Pvp[mail.MailId]);
            }
            if (sources.Surprise.Contains(ownerMail))
            {
                sources.RequireFestival();
                FestivalPlayerSendService.VerifySurpriseMail(mail, sources.Surprise[ownerMail]);
            }
            if (isCrossWeek)
                CrossDragonLegendService.VerifyProtectedWeekMail(accountId, mail, sources.CrossWeek[ownerMail]);
            foreach (var verifier in extra)
                verifier(data, accountId, mail);
            P3cMultiZoneHost.ValidateClaimMail(accountId, mail, sources.P3c[(owner, mail.MailId)]);
        }
        return hasPrincipal;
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
    private void Save(SaveData data, string key, string requestHash, string sourceHash, IMessage response, DateTimeOffset now, ZeroPurchaseMailClaim? principal)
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
        if (principal is not null) store.RegisterFinalReceipt(data, key, record);
    }

    private static ZeroPurchaseMailClaim CaptureZeroPurchase(SaveData data, AccountRecord account, EnterWorldResponse world, byte[] request, ulong[] read, ulong[] claimed)
    {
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
        var sources = new MailSourceBatch(data);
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
                (_, selected, claimed) = SelectClaimAll(world, now);
            if (!selected.Select(row => row.MailId).SequenceEqual(fact.ReadIds) || !claimed.Select(row => row.MailId).SequenceEqual(fact.ClaimedIds) ||
                SourceHash(selected) != record.MailSourceSha256 || !claimed.Any(mail => sources.Principal.Contains(mail.MailId)))
                throw new InvalidDataException("Zero-purchase claim input changed its complete original selected mail source.");
            var grant = Grant(account, world, now, MapRewards(data, account.AccountId, claimed, sources).Rewards);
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
