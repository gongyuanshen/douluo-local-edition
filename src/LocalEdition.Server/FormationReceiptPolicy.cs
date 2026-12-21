using Google.Protobuf;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record LegacyFormationReceipt(ulong AccountId, ushort Command, string OperationKey, string RecordSha256);
public sealed record FormationReceiptAudit(string Version, string StoreIdentity, string? LegacyBackupSha256, string? LegacyBackupPath,
    long ActivatedAtMs, LegacyFormationReceipt[] LegacyReceipts, LegacyFormationReceipt[] CurrentReceipts, string Signature,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] PartnerRecoveryActivation? PartnerRecovery=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] RecruitU06Activation? RecruitU06=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] TitleActivation? Titles=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] TitleAcquisitionActivation? TitleAcquisition=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] MineActivation? Mine=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] SausageFeastActivation? SausageFeast=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] NightMarketActivation? NightMarket=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] NightMarketBuffActivation? NightMarketBuffs=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] VoucherChainActivation? NightMarketVouchers=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] OpeningFundActivation? OpeningFund=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] ZeroPurchaseActivation? ZeroPurchase=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] SourceMineActivation? SourceMine=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? SevenDayRebateActivationSha256=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? WonderlandCheckpointActivationSha256=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? FieldFightActivationSha256=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? TemporaryVipActivationSha256=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] LuckyDrawActivation? LuckyDraw=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] FestivalExchangeActivation? FestivalExchange=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] GuildAutoDissolveActivation? GuildAutoDissolve=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] SoulBoneRobPvpActivation? SoulBonePvp=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] FestivalSendActivation? FestivalSend=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] CrossFoundationActivation? CrossFoundation=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DragonTreasureRankActivation? DragonTreasureRank=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] CrossHomeZoneBinding? CrossHomeZone=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] CrossGroupDupActivation? CrossGroupDup=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] CrossDragonLegendActivation? CrossDragonLegend=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] CrossFieldFightActivation? CrossFieldFight=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] BanxiaRetirementStamp? BanxiaRetirement=null);
internal sealed record FormationReceiptAuthority(string Version, string StoreIdentity, string RegistrySha256, byte[] SigningKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublicationActivationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TitleActivationSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TitleAcquisitionActivationSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MineActivationSha256 = null);

public static class FormationReceiptPolicy
{
    public const string Version="formation-receipts-v1";
    public const string SourceSalesFormat="source-specific-sales-v1";
    public const string PartnerRefundFormat="personal-partner-actual-refund-v1";
    public const string AuthoritySuffix=".formation-authority";
    private const int NativeAuditForkMinReceipts = 400;
    private sealed record VerifiedDigests(
        FormationReceiptAuthority? Authority,
        byte[]? AuthorityKey,
        byte[] TicketKey,
        Dictionary<string, (OperationRecord Record, string Sha256)> Entries);
    private static readonly ConditionalWeakTable<SaveData, VerifiedDigests> VerifiedCommitDigests = new();
    public static string Identity(SaveData data)=>Hash(data.TicketSigningKey);
    public static string Hash(byte[] value)=>Convert.ToHexString(SHA256.HashData(value));
    public static string RecordHash(OperationRecord record)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        return Convert.ToHexString(CanonicalJsonHash.Finish(hash, record));
    }
    internal static string RegistryHash(LegacyFormationReceipt[] rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        return Convert.ToHexString(CanonicalJsonHash.Finish(hash, rows));
    }
    internal static FormationReceiptAuthority NewAuthority(SaveData data,LegacyFormationReceipt[] rows)=>
        new(Version,Identity(data),RegistryHash(rows),RandomNumberGenerator.GetBytes(32));
    internal static FormationReceiptAudit Audit(SaveData data,FormationReceiptAuthority authority,string? backup,long at,LegacyFormationReceipt[] rows,string? backupPath)
    {
        var value=new FormationReceiptAudit(Version,Identity(data),backup,backupPath,at,rows,[],"");
        return value with{Signature=Convert.ToHexString(AuditSignature(authority,value))};
    }
    private static byte[] AuditSignature(FormationReceiptAuthority authority, FormationReceiptAudit value)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, authority.SigningKey);
        return CanonicalJsonHash.Finish(hash, value with { Signature = "" });
    }
    internal static FormationReceiptAuthority? LoadAuthority(string path)
    {
        var file=Path.GetFullPath(path)+AuthoritySuffix;
        if(!File.Exists(file))return null; // Absence is only legal for a genuinely unactivated save; Open checks that state explicitly.
        FormationReceiptAuthority value;
        try
        {
            value=JsonSerializer.Deserialize<FormationReceiptAuthority>(File.ReadAllBytes(file))??throw new InvalidDataException("Formation receipt authority is null.");
        }
        catch(JsonException error)
        {
            throw new InvalidDataException("Formation receipt authority contains invalid JSON or encoded values: "+file,error);
        }
        if((value.Version != Version && value.Version != WorldPublicationPolicy.AuthorityVersion) || value.SigningKey is not {Length:32} || !Hex(value.StoreIdentity) || !Hex(value.RegistrySha256) ||
            value.Version == Version && value.PublicationActivationId is not null || value.Version == WorldPublicationPolicy.AuthorityVersion && !WorldPublicationPolicy.IsActivationId(value.PublicationActivationId) || value.TitleActivationSha256 is not null && !Hex(value.TitleActivationSha256)||value.TitleAcquisitionActivationSha256 is not null&&!Hex(value.TitleAcquisitionActivationSha256) || value.MineActivationSha256 is not null && !Hex(value.MineActivationSha256))
            throw new InvalidDataException("Formation receipt authority has an invalid version, identity or registry hash.");
        return value;
    }
    internal static void WriteAuthority(string path,FormationReceiptAuthority authority)
    {
        var target=Path.GetFullPath(path)+AuthoritySuffix;var owned=false;var complete=false;
        try
        {
            using var file=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);owned=true;
            JsonSerializer.Serialize(file,authority);file.Flush(flushToDisk:true);complete=true;
        }
        finally
        {
            if(owned && !complete)File.Delete(target);
        }
    }
    internal static bool V1(OperationRecord record)=>record.ReceiptFormat is SoulToolService.Version or HiddenWeaponSourceCatalog.Version;
    internal static bool V2(OperationRecord record)=>record.ReceiptFormat is BeastService.CoreContextReceiptFormat or SoulBoneRobService.CoreContextReceiptFormat or ArenaService.CoreContextReceiptFormat or DungeonService.CoreContextReceiptFormat or SoulToolService.HeartContextReceiptFormat or HiddenWeaponService.HeartContextReceiptFormat or DivinityService.CoreContextReceiptFormat or SoulToolService.CoreContextReceiptFormat or HiddenWeaponService.CoreContextReceiptFormat or HeartMethodService.CoreContextReceiptFormat or ForbiddenShopCatalog.Version or DungeonService.PrivilegeSweepFormat or ForbiddenCatalog.Version or ForbiddenFriendService.Version or FriendEnergyMigration.Version or ForbiddenService.PatrolEventFormat or ForbiddenService.SweepRequestFormat or ForbiddenService.SweepStepFormat || SoulCoreService.IsReceipt(record);
    internal static bool V3(OperationRecord record)=>record.PartnerInvestment is not null || record.PartnerRecovery is not null || record.ReceiptFormat is SourceSalesFormat or PartnerRefundFormat or PartnerRecoveryService.Version;
    private static bool Current(OperationRecord record)=>ShrekAcademyService.IsReceipt(record)||LuckyCarnivalService.IsReceipt(record)||TianMaRacingService.IsReceipt(record)||HeroAwakeningService.IsResetReceipt(record)||SoulSpiritService.IsBatchReceipt(record)||SocialMailService.IsReceipt(record)||CrossFoundationService.IsMirrorReceipt(record)||DragonTreasureService.IsRankReceipt(record)||SoulBoneRobService.IsPvpReceipt(record)||DragonTreasureService.IsReceipt(record)||FestivalActivityService.IsCurrentReceipt(record)||FestivalSendSupplyCatalog.IsReceipt(record)||FestivalPlayerSendService.IsSendReceipt(record)||FestivalPlayerSendService.IsCandyUseReceipt(record)||LuckyDrawSupplyCatalog.IsReceipt(record)||LuckyDrawService.IsReceipt(record)||LuckyDrawService.IsBoxUseReceipt(record)||record.LuckyDrawStageDrop is not null||TimedDressSupplyCatalog.IsReceipt(record)||PermanentDressSupplyCatalog.IsReceipt(record)||TemporaryVipSupplyCatalog.IsReceipt(record)||LevelGiftService.IsDiamondReceipt(record)||PremiumRouletteService.IsWeekendDiamondReceipt(record)||UserBarrageService.IsReceipt(record)||TemporaryVipService.IsReceipt(record)||PremiumRouletteService.IsWeekendReceipt(record)||FieldFightService.IsReceipt(record)||WonderlandCheckpointService.IsReceipt(record)||SevenDayRebateService.IsReceipt(record)||SourceMineService.IsReceipt(record)||ClaimCenterService.IsReceipt(record)||ZeroPurchaseService.IsReceipt(record)||OpeningFundService.IsReceipt(record)||MonthCardService.IsReceipt(record)||VoucherRedemptionService.IsReceipt(record)||VoucherCampaignService.IsReceipt(record)||VoucherCommerceService.IsReceipt(record)||PrivilegeInvestmentService.IsReceipt(record)||NightMarketVoucherService.IsReceipt(record)||NightMarketBuffService.IsReceipt(record)||NightMarketService.IsReceipt(record)||FunAnswerService.IsReceipt(record)||HorseRacingService.IsReceipt(record)||HorseRacingService.IsPhase2Receipt(record)||ArenaService.IsPeakRoadReceipt(record)||DailyDungeonService.IsReceipt(record)||SausageFeastService.IsReceipt(record)||LevelGiftService.IsExchangeReceipt(record)||PremiumRouletteService.IsReceipt(record)||SignInAdvancedMigration.IsReceipt(record)||ForbiddenDailyMigration.IsClaimReceipt(record)||DragonLegendService.IsReceipt(record)||GroupDupService.IsReceipt(record)||CrossGroupDupService.IsLeaderReceipt(record)||GuildWarService.IsReceipt(record)||GuildBossRewardService.IsReceipt(record)||GuildBossService.IsReceipt(record)||GuildDungeonResetService.IsReceipt(record)||GuildDungeonTreasureService.IsReceipt(record)||GuildDungeonChapterRewardService.IsReceipt(record)||GuildTimedShopService.IsReceipt(record)||GuildDungeonService.IsReceipt(record)||GuildResearchService.IsReceipt(record)||record.GuildResearchContext is not null||record.GuildResearchIncome is not null||GuildService.IsEconomyReceipt(record)||GuildService.IsReceipt(record)||ChatService.IsReceipt(record)||record.GodKingReceipt is not null||record.ReceiptFormat is ArenaService.GodKingReceiptFormat or ArenaService.GodKingEventFormat||ArenaService.IsRulerReceipt(record)||record.ReceiptFormat==WorldBossService.ReceiptFormat||DressService.IsReceipt(record)||record.DressBattleVersion is not null||record.ReceiptFormat is SoulWeaponService.Version or SoulWeaponService.CastUpgradeVersion or SoulWeaponService.SyncMirrorVersion||record.SoulWeaponBattleVersion is not null||record.ReceiptFormat==DivineWingService.Version||record.DivineWingBattleVersion is not null||record.ReceiptFormat==AncientRuinsService.ReceiptFormat||V2(record)||V3(record)||SeaTrialService.IsReceipt(record)||SeaTrialTeamService.IsLeaderReceipt(record)||RecruitU06Service.IsReceipt(record)||TitleService.IsReceipt(record)||record.TitleReceipt is not null||record.ReceiptFormat==TitleService.BadgeReceiptFormat||record.TitleBadgeReceipt is not null||record.TitleEconomy is not null||record.TitleContext is not null||record.TitleAcquisitionWin is not null||record.TitleAcquisitionReceipt is not null||record.ReceiptFormat==TitleAcquisitionService.ReceiptFormat||record.ReceiptFormat==MineService.ReceiptFormat||record.MineReceipt is not null||record.ReceiptFormat==MineService.WeeklyFormat||record.MineWeeklyReceipt is not null||CrossFieldFightService.IsHomeReceipt(record)||record.P3cHomeCrossReceipt is not null||PeakArenaService.IsHomeReceipt(record)||CrossServerHegemonyService.IsHomeReceipt(record)||record.ReceiptFormat==MedalShopService.ReceiptFormat;
    // A synchronous startup-only proof for this exact detached root, never a cache on mutable live data.
    internal sealed class StartupAudit
    {
        private readonly SaveData _root;
        internal StartupAudit(SaveData root)
        {
            Validate(root);
            _root = root;
        }
        internal bool IsFor(SaveData root) => ReferenceEquals(_root, root);
        internal void ConfirmStillValid() => Validate(_root);
    }

    internal static void Validate(SaveData data, StartupAudit? startupAudit)
    {
        if (startupAudit is null) Validate(data);
        else if (!startupAudit.IsFor(data))
            throw new InvalidDataException("Startup receipt proof belongs to a different save snapshot.");
    }

    public static void RequireCurrent(SaveData data) => RequireCurrent(data, null);

    internal static void RequireCurrent(SaveData data, StartupAudit? startupAudit)
    {
        Validate(data, startupAudit);
        if(data.FormationReceiptRulesVersion!=Version && data.FormationReceiptRulesVersion!=WorldPublicationPolicy.FormationRulesVersion)
            throw new InvalidDataException("Formation receipt consumption requires explicit --migrate-formation-receipts with the complete trusted legacy backup and its SHA256.");
    }
    public static void Validate(SaveData data) => ValidateCore(data, null);

    // Origin must be the exact already-validated committed root; new or changed wire still gets full decoding.
    internal static void ValidateCommit(SaveData data, SaveData origin) => ValidateCore(data, origin);

    private static void ValidateCore(SaveData data, SaveData? origin)
    {
        StoreCommitEvents.Log.Write(origin is null ? "FormationReceiptAudit" : "FormationReceiptCommitAudit",
            new EventSourceOptions { Level = EventLevel.Verbose });
        WorldPublicationPolicy.Validate(data);
        FieldFightService.ValidateState(data);
        TemporaryVipService.ValidateState(data);
        WonderlandCheckpointService.ValidateState(data);
        VerifiedDigests? originDigests = null;
        if (origin is not null &&
            VerifiedCommitDigests.TryGetValue(origin, out var candidateDigests) &&
            ReferenceEquals(data.FormationReceiptAuthority, candidateDigests.Authority) &&
            (candidateDigests.Authority is null ||
             (candidateDigests.AuthorityKey is not null && candidateDigests.Authority.SigningKey.AsSpan().SequenceEqual(candidateDigests.AuthorityKey))) &&
            data.TicketSigningKey.AsSpan().SequenceEqual(candidateDigests.TicketKey))
        {
            originDigests = candidateDigests;
        }
        // The same current receipt can also be a rebate expense; authenticate its unchanged bytes once per call.
        var rebateDigests = data.SevenDayRebate is null ? null : new Dictionary<OperationRecord, string>(ReferenceEqualityComparer.Instance);
        if (rebateDigests is not null && originDigests is not null && data.SevenDayRebate?.Spends is { } spends)
        {
            foreach (var fact in spends)
            {
                if (fact is not null && fact.OperationKey is not null &&
                    data.Operations.TryGetValue(fact.OperationKey, out var op) &&
                    originDigests.Entries.TryGetValue(fact.OperationKey, out var prior) &&
                    SaveDataCloner.AreOperationRecordsEqual(prior.Record, op))
                {
                    rebateDigests.TryAdd(op, prior.Sha256);
                }
            }
        }
        var packedRecordHash = RecordHashMemo.Begin(data);
        string ExactHash(OperationRecord record) => packedRecordHash is null ? RecordHash(record) : packedRecordHash(record);
        SevenDayRebateService.ValidateState(data, rebateDigests is null ? null : Digest);
        string Digest(OperationRecord record)
        {
            if (rebateDigests is null) return ExactHash(record);
            if (!rebateDigests.TryGetValue(record, out var hash))
                rebateDigests.Add(record, hash = ExactHash(record));
            return hash;
        }
        string DigestByKey(string key, OperationRecord record)
        {
            if (originDigests is not null &&
                originDigests.Entries.TryGetValue(key, out var prior) &&
                SaveDataCloner.AreOperationRecordsEqual(prior.Record, record))
                return prior.Sha256;
            return Digest(record);
        }
        if(data.FormationReceiptAuthority is{} titleAnchor&&titleAnchor.TitleActivationSha256!=(data.FormationReceiptAudit?.Titles is{} titleActivation?TitleMigration.ActivationHash(titleActivation):null))throw new InvalidDataException("Title activation differs from the independently loaded paired authority; restore or reopen the exact complete pair.");
        if(data.FormationReceiptAuthority is{} acquisitionAnchor&&acquisitionAnchor.TitleAcquisitionActivationSha256!=(data.FormationReceiptAudit?.TitleAcquisition is{} acquisition?TitleAcquisitionMigration.ActivationHash(acquisition):null))throw new InvalidDataException("Title source activation differs from its independently loaded paired authority.");
        var equipmentKeys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var forbiddenShopKeys = new Dictionary<ulong, List<string>>();
        void IndexEquipmentKey(string key, OperationRecord record)
        {
            if (record.ReceiptFormat != EquipmentService.PaidHistoryFormat) return;
            var end = key.IndexOf('/');
            if (end < 0) return;
            var owner = key[..end];
            if (!equipmentKeys.TryGetValue(owner, out var keys)) equipmentKeys.Add(owner, keys = []);
            keys.Add(key);
        }
        if(data.FormationReceiptRulesVersion is null && data.FormationReceiptAudit is null)
        {
            if(data.FormationReceiptAuthority is not null || data.TianMaRacing is not null || data.Accounts.Any(account=>account.SoulCore is not null||account.RecruitU06 is not null||account.VoucherBalance!=0) || data.Operations.Values.Any(record=>V1(record)||Current(record)))
                throw new InvalidDataException("Formation receipt version is absent; existing domain history requires explicit backed-up migration.");
            RecruitU06Service.ValidateState(data, origin);
            TitleService.ValidateState(data);
            TitleAcquisitionService.ValidateState(data);
            MineStorage.ValidateState(data);
            OpeningFundMigration.ValidateState(data);
            ZeroPurchaseMigration.ValidateState(data);
            SourceMineMigration.ValidateState(data);
            ClaimCenterService.ValidateState(data);
            DragonTreasureService.ValidateUnactivated(data);
            LuckyDrawMigration.ValidateState(data);
            FestivalActivityMigration.ValidateState(data);
            GuildAutoDissolveMigration.ValidateState(data);
            SoulBoneRobPvpMigration.ValidateState(data);
            FestivalPlayerSendMigration.ValidateState(data);
            CrossFoundationMigration.ValidateState(data);
            DragonTreasureRankMigration.ValidateState(data);
            CrossGroupDupMigration.ValidateState(data);
            CrossDragonLegendMigration.ValidateState(data);
            CrossFieldFightMigration.ValidateState(data);
            ActivityReceiptReadIndex.RecordSocialMailTimes(data, []);
            ActivityReceiptReadIndex.RecordSoulToolKeys(data, []);
            foreach (var (key, record) in data.Operations)
            {
                IndexEquipmentKey(key, record);
                ForbiddenService.IndexShopProofOperation(forbiddenShopKeys, key, record);
            }
            ActivityReceiptReadIndex.RecordEquipmentKeys(data, equipmentKeys);
            ActivityReceiptReadIndex.RecordForbiddenShopKeys(data, forbiddenShopKeys);
            return; // Proven no-domain-history legacy login stays unchanged and is not activated here.
        }
        if(data.FormationReceiptAuthority is{} mineAnchor&&mineAnchor.MineActivationSha256!=(data.FormationReceiptAudit?.Mine is{} mineActivation?MineMigration.ActivationHash(mineActivation):null))throw new InvalidDataException("Mine activation differs from the independently loaded paired authority.");
        var audit=data.FormationReceiptAudit;
        PartnerRecoveryMigration.Validate(audit?.PartnerRecovery);
        if((data.FormationReceiptRulesVersion!=Version && data.FormationReceiptRulesVersion!=WorldPublicationPolicy.FormationRulesVersion) || audit is null || audit.Version!=Version || audit.StoreIdentity!=Identity(data) ||
            audit.LegacyReceipts is null || audit.CurrentReceipts is null || audit.ActivatedAtMs<0 || !Hex(audit.Signature) ||
            audit.LegacyBackupSha256 is not null && (!Hex(audit.LegacyBackupSha256) || string.IsNullOrWhiteSpace(audit.LegacyBackupPath) || !Path.IsPathFullyQualified(audit.LegacyBackupPath)) ||
            audit.LegacyBackupSha256 is null && audit.LegacyBackupPath is not null ||
            audit.LegacyReceipts.Length>0 && audit.LegacyBackupSha256 is null ||
            HasDuplicateOperationKeys(audit.LegacyReceipts, audit.CurrentReceipts))
            throw new InvalidDataException("Formation receipt audit version, identity, backup or legacy registry is invalid.");
        if(data.FormationReceiptAuthority is { } authority)
        {
            var signature=Convert.ToHexString(AuditSignature(authority,audit));
            if(authority.StoreIdentity!=audit.StoreIdentity || authority.RegistrySha256!=RegistryHash(audit.LegacyReceipts) ||
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(signature),Convert.FromHexString(audit.Signature)))
                throw new InvalidDataException("Formation receipt audit differs from its independent authority anchor.");
        }
        else if(audit.LegacyReceipts.Length>0 || audit.CurrentReceipts.Length>0)
            throw new InvalidDataException("Legacy formation receipts require their independently loaded authority anchor; a save header cannot authorize itself.");
        var validatedLegacyKeys = new HashSet<string>(audit.LegacyReceipts.Length, StringComparer.Ordinal);
        foreach(var row in audit.LegacyReceipts)
        {
            if(row.AccountId==0 || !Hex(row.RecordSha256) || !data.Operations.TryGetValue(row.OperationKey,out var record) ||
                !V1(record) || !TrySplitOperationKey(row.OperationKey, out var owner, out var command, out _) ||
                !MatchesUlong(owner, row.AccountId) || !MatchesUshort(command, row.Command) || DigestByKey(row.OperationKey, record)!=row.RecordSha256)
                throw new InvalidDataException("An authorized legacy formation operation was deleted, changed, moved or replaced by a newer receipt.");
            validatedLegacyKeys.Add(row.OperationKey);
        }
        foreach(var (key,_) in data.Operations.Where(pair=>V1(pair.Value)))
            if(!validatedLegacyKeys.Contains(key))
                throw new InvalidDataException("This v1 formation receipt has no independently frozen genuine-legacy authorization.");
        var validatedCurrentKeys = new HashSet<string>(audit.CurrentReceipts.Length, StringComparer.Ordinal);
        using var runtimeScope = SoulCoreContextAuditCache.EnterRuntime(data, out var publishAuditProjections);
        var verifiedRows = SoulCoreContextAuditCache.NewVerifiedRows(data);
        var lastSocialMailBySender = new Dictionary<ulong, long>();
        foreach(var row in audit.CurrentReceipts)
        {
            if(!data.Operations.TryGetValue(row.OperationKey,out var record) || !Current(record) || DigestByKey(row.OperationKey, record)!=row.RecordSha256 ||
                !TrySplitOperationKey(row.OperationKey, out var owner, out var command, out var operationId) || !MatchesUlong(owner, row.AccountId) ||
                !IsHex32(operationId) ||
                !MatchesCurrentCommandSegment(command, row.Command, record) ||
                record.P3cHomeCrossReceipt is not null && row.Command != 0 ||
                CrossGroupDupService.IsLeaderReceipt(record) && row.Command != 221 ||
                SeaTrialTeamService.IsLeaderReceipt(record) && row.Command != 33)
                throw new InvalidDataException("A real v2 formation receipt was deleted, rolled back, moved or relabeled.");
            validatedCurrentKeys.Add(row.OperationKey);
            verifiedRows?.Add(row.OperationKey, new(record, row.RecordSha256));
            if (row.Command == SocialMailService.Command) lastSocialMailBySender[row.AccountId] = record.CommittedAtMs;
        }
        var soulToolKeys = new Dictionary<ulong, List<string>>();
        var lifecycleKeys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach(var (key, record) in data.Operations)
        {
            IndexEquipmentKey(key, record);
            ForbiddenService.IndexShopProofOperation(forbiddenShopKeys, key, record);
            var end = key.IndexOf('/');
            if (end >= 0 && key.AsSpan(end).StartsWith("/80/", StringComparison.Ordinal))
            {
                var owner = key[..end];
                if (!lifecycleKeys.TryGetValue(owner, out var keys)) lifecycleKeys.Add(owner, keys = []);
                keys.Add(key);
            }
            if (Current(record) && !validatedCurrentKeys.Contains(key))
                throw new InvalidDataException("A v2 formation receipt has no actual committed audit entry.");
            if (SoulToolService.IsReceiptFormat(record.ReceiptFormat))
            {
                var accountId = ulong.Parse(key.AsSpan(0, key.IndexOf('/')), System.Globalization.CultureInfo.InvariantCulture);
                if (!soulToolKeys.TryGetValue(accountId, out var owned)) soulToolKeys.Add(accountId, owned = []);
                owned.Add(key);
            }
        }
        using var verifiedReceiptBinding = SoulCoreContextAuditCache.BindVerifiedRows(data, verifiedRows);
        GuildWarIncome.Validate(data);
        PartnerInvestmentLedger.Validate(data);
        SoulCoreService.ValidateState(data);
        RecruitU06Service.ValidateState(data, origin);
        TitleService.ValidateState(data);
        TitleAcquisitionService.ValidateState(data);
        MineStorage.ValidateState(data);
        SausageFeastMigration.ValidateState(data);
        NightMarketMigration.ValidateState(data);
        NightMarketBuffMigration.ValidateState(data);
        VoucherChainMigration.ValidateState(data);
        VoucherCommerceService.ValidateHistory(data);
        VoucherRedemptionService.ValidateState(data, audit);
        TianMaRacingStatePolicy.Validate(data);
        TemporaryVipSupplyCatalog.ValidateHistory(data);
        PermanentDressSupplyCatalog.ValidateHistory(data);
        LuckyDrawSupplyCatalog.ValidateHistory(data);
        FestivalSendSupplyCatalog.ValidateHistory(data);
        OpeningFundMigration.ValidateState(data);
        ZeroPurchaseMigration.ValidateState(data);
        SourceMineMigration.ValidateState(data);
        ClaimCenterService.ValidateState(data);
        DragonTreasureService.ValidateShape(data);
        LuckyDrawMigration.ValidateState(data);
        FestivalActivityMigration.ValidateState(data);
        GuildAutoDissolveMigration.ValidateState(data);
        SoulBoneRobPvpMigration.ValidateState(data);
        FestivalPlayerSendMigration.ValidateState(data);
        CrossFoundationMigration.ValidateState(data);
        DragonTreasureRankMigration.ValidateState(data);
        CrossGroupDupMigration.ValidateState(data);
        CrossDragonLegendMigration.ValidateState(data);
        CrossFieldFightMigration.ValidateState(data);
        ActivityReceiptReadIndex.RecordSocialMailTimes(data, lastSocialMailBySender);
        ActivityReceiptReadIndex.RecordSoulToolKeys(data, soulToolKeys);
        ActivityReceiptReadIndex.RecordEquipmentKeys(data, equipmentKeys);
        ActivityReceiptReadIndex.RecordHiddenLifecycleKeys(data, lifecycleKeys);
        ActivityReceiptReadIndex.RecordForbiddenShopKeys(data, forbiddenShopKeys);
        publishAuditProjections?.Invoke();
        RecordVerifiedCommitDigests(data, audit);
    }

    private static void RecordVerifiedCommitDigests(SaveData data, FormationReceiptAudit audit)
    {
        var spendCount = data.SevenDayRebate?.Spends?.Length ?? 0;
        var entries = new Dictionary<string, (OperationRecord Record, string Sha256)>(
            audit.LegacyReceipts.Length + audit.CurrentReceipts.Length + spendCount, StringComparer.Ordinal);
        foreach (var row in audit.LegacyReceipts)
            entries[row.OperationKey] = (data.Operations[row.OperationKey], row.RecordSha256);
        foreach (var row in audit.CurrentReceipts)
            entries[row.OperationKey] = (data.Operations[row.OperationKey], row.RecordSha256);
        if (data.SevenDayRebate?.Spends is { } spends)
        {
            foreach (var fact in spends)
            {
                if (!entries.ContainsKey(fact.OperationKey) && data.Operations.TryGetValue(fact.OperationKey, out var op))
                    entries[fact.OperationKey] = (op, fact.RecordSha256);
            }
        }
        var authority = data.FormationReceiptAuthority;
        VerifiedCommitDigests.AddOrUpdate(data, new VerifiedDigests(
            authority,
            authority?.SigningKey.ToArray(),
            data.TicketSigningKey.ToArray(),
            entries));
    }

    private static bool HasDuplicateOperationKeys(LegacyFormationReceipt[] legacy, LegacyFormationReceipt[] current)
    {
        var seen = new HashSet<string>(legacy.Length + current.Length, StringComparer.Ordinal);
        foreach (var row in legacy)
            if (row is null || row.OperationKey is null || !seen.Add(row.OperationKey)) return true;
        foreach (var row in current)
            if (row is null || row.OperationKey is null || !seen.Add(row.OperationKey)) return true;
        return false;
    }

    private static bool TrySplitOperationKey(string key, out ReadOnlySpan<char> owner, out ReadOnlySpan<char> command, out ReadOnlySpan<char> operationId)
    {
        var span = key.AsSpan();
        var first = span.IndexOf('/');
        if (first < 0) { owner = command = operationId = default; return false; }
        var rest = span[(first + 1)..];
        var second = rest.IndexOf('/');
        if (second < 0) { owner = command = operationId = default; return false; }
        var tail = rest[(second + 1)..];
        if (tail.IndexOf('/') >= 0) { owner = command = operationId = default; return false; }
        owner = span[..first];
        command = rest[..second];
        operationId = tail;
        return true;
    }

    private static bool MatchesUlong(ReadOnlySpan<char> span, ulong value)
    {
        Span<char> buffer = stackalloc char[24];
        return value.TryFormat(buffer, out var written, provider: CultureInfo.InvariantCulture) &&
               span.SequenceEqual(buffer[..written]);
    }

    private static bool MatchesUshort(ReadOnlySpan<char> span, ushort value)
    {
        Span<char> buffer = stackalloc char[8];
        return value.TryFormat(buffer, out var written, provider: CultureInfo.InvariantCulture) &&
               span.SequenceEqual(buffer[..written]);
    }

    private static bool IsHex32(ReadOnlySpan<char> span)
    {
        if (span.Length != 32) return false;
        foreach (var c in span)
            if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }

    private static bool MatchesCurrentCommandSegment(ReadOnlySpan<char> command, ushort rowCommand, OperationRecord record)
    {
        if (rowCommand == 0)
        {
            if (record.P3cHomeCrossReceipt is { } p3c)
                return command.StartsWith("cross.", StringComparison.Ordinal) && command[6..].SequenceEqual(p3c.Feature);
            if (CrossFoundationService.IsMirrorReceipt(record))
                return command.SequenceEqual(CrossFoundationService.ExpectedMirrorSegment(record.CrossMirrorReceipt!.Feature));
            if (record.ReceiptFormat == CrossFieldFightService.CrossEventFormat)
                return command.SequenceEqual(CrossFieldFightService.CrossEventNamespace);
            if (record.ReceiptFormat == TemporaryVipService.EventFormat)
                return command.SequenceEqual(TemporaryVipService.EventNamespace);
            if (record.ReceiptFormat == TianMaRacingRules.SettleEventVersion)
                return command.SequenceEqual(TianMaRacingRules.SettleEventNamespace);
            if (record.ReceiptFormat == FieldFightService.EventFormat)
                return command.SequenceEqual(FieldFightService.EventNamespace);
            if (record.ReceiptFormat == SourceMineService.EventFormat)
                return command.SequenceEqual(SourceMineService.EventNamespace);
            if (record.ReceiptFormat == ZeroPurchaseService.EventFormat)
                return command.SequenceEqual(ZeroPurchaseService.EventNamespace);
            if (ArenaService.IsPeakRoadEvent(record))
                return command.SequenceEqual(ArenaService.PeakRoadEventNamespace);
            if (record.ReceiptFormat == ArenaService.GodKingEventFormat)
                return command.SequenceEqual(ArenaService.GodKingEventNamespace);
            if (record.ReceiptFormat == ArenaService.RulerEventFormat)
                return command.SequenceEqual(ArenaService.RulerEventNamespace);
            if (record.ReceiptFormat == MineService.WeeklyFormat)
                return command.SequenceEqual(MineService.WeeklyNamespace);
            if (record.ReceiptFormat == ForbiddenService.PatrolEventFormat)
                return command.SequenceEqual(ForbiddenService.PatrolSystemNamespace);
            if (record.ReceiptFormat == ForbiddenService.SweepStepFormat)
                return command.SequenceEqual(ForbiddenService.SweepStepNamespace);
        }
        return MatchesUshort(command, rowCommand);
    }
    internal static void ActivateCrossGroupDup(SaveData data, CrossGroupDupActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.CrossGroupDup is not null) throw new InvalidDataException("CrossGroupDup activation cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("CrossGroupDup activation requires the independent authority.");
        var next = audit with { CrossGroupDup = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateCrossDragonLegend(SaveData data, CrossDragonLegendActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.CrossDragonLegend is not null) throw new InvalidDataException("CrossDragonLegend activation cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("CrossDragonLegend activation requires the independent authority.");
        var next = audit with { CrossDragonLegend = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateCrossFieldFight(SaveData data, CrossFieldFightActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.CrossFieldFight is not null) throw new InvalidDataException("CrossFieldFight activation cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("CrossFieldFight activation requires the independent authority.");
        var next = audit with { CrossFieldFight = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateCrossFoundation(SaveData data, CrossFoundationActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.CrossFoundation is not null) throw new InvalidDataException("CrossFoundation activation cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("CrossFoundation activation requires the independent authority.");
        var next = audit with { CrossFoundation = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void BindCrossHomeZone(SaveData data, CrossHomeZoneBinding binding)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.CrossFoundation is not null || audit.CrossHomeZone is not null)
            throw new InvalidDataException("Cross-server home zone binding cannot replace an existing activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Home zone binding requires its independent authority.");
        var next = audit with { CrossHomeZone = binding, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateDragonTreasureRank(SaveData data, DragonTreasureRankActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.DragonTreasureRank is not null) throw new InvalidDataException("DragonTreasureRank activation cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("DragonTreasureRank activation requires the independent authority.");
        var next = audit with { DragonTreasureRank = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateGuildAutoDissolve(SaveData data, GuildAutoDissolveActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.GuildAutoDissolve is not null) throw new InvalidDataException("Guild auto-dissolve activation cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Guild auto-dissolve activation requires the independent authority.");
        var next = audit with { GuildAutoDissolve = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateSoulBonePvp(SaveData data, SoulBoneRobPvpActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.SoulBonePvp is not null || data.SoulBoneRob?.PvpActivation is not null)
            throw new InvalidDataException("Soul-bone PvP activation cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Soul-bone PvP activation requires the independent authority.");
        data.SoulBoneRob!.PvpActivation = activation;
        var next = audit with { SoulBonePvp = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateFestivalSend(SaveData data, FestivalSendActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.FestivalSend is not null) throw new InvalidDataException("Festival player-send activation cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Festival player-send activation requires independent authority.");
        var next = audit with { FestivalSend = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateLuckyDraw(SaveData data, LuckyDrawActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.LuckyDraw is not null) throw new InvalidDataException("LuckyDraw activation cannot replace a signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("LuckyDraw activation requires independent authority.");
        var next = audit with { LuckyDraw = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateFestivalExchange(SaveData data, FestivalExchangeActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.FestivalExchange is not null) throw new InvalidDataException("Festival exchange activation cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Festival exchange activation requires the independent authority.");
        var next = audit with { FestivalExchange = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void RecordBanxiaRetirement(SaveData data, BanxiaRetirementStamp stamp)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.BanxiaRetirement is not null) throw new InvalidDataException("Cannot replace the signed Banxia retirement.");
        var next = audit with { BanxiaRetirement = stamp, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(data.FormationReceiptAuthority!, next)) };
        Validate(data);
    }
    internal static void ActivateTemporaryVip(SaveData data, TemporaryVipActivation activation)
    {
        RequireOpenAuthority(data);
        var audit = data.FormationReceiptAudit ?? throw new InvalidDataException("Temporary-VIP requires the original receipt audit.");
        var authority = data.FormationReceiptAuthority!;
        if (data.TemporaryVipActivation is not null || audit.TemporaryVipActivationSha256 is not null || data.Accounts.Any(account => account.TemporaryVip is not null))
            throw new InvalidDataException("Temporary-VIP activation cannot overwrite existing state.");
        data.TemporaryVipActivation = activation;
        foreach (var baseline in activation.Baselines) WorldService.RequireAccount(data, baseline.AccountId).TemporaryVip = baseline;
        var next = audit with { TemporaryVipActivationSha256 = Hash(JsonSerializer.SerializeToUtf8Bytes(activation)), Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
    }
    internal static void ActivateFieldFight(SaveData data, FieldFightState state)
    {
        RequireOpenAuthority(data);
        var audit = data.FormationReceiptAudit ?? throw new InvalidDataException("Field-fight activation needs the existing receipt audit.");
        if (audit.FieldFightActivationSha256 is not null || data.FieldFight is not null)
            throw new InvalidDataException("Field fight cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Field-fight activation needs paired authority.");
        var next = audit with { FieldFightActivationSha256 = FieldFightService.ActivationHash(state), Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        data.FieldFight = FieldFightService.Seal(data, state);
    }

    internal static void ActivateWonderlandCheckpoints(SaveData data, WonderlandCheckpointState state)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.WonderlandCheckpointActivationSha256 is not null || data.WonderlandCheckpoints is not null)
            throw new InvalidDataException("Wonderland cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Wonderland activation needs paired authority.");
        var next = audit with { WonderlandCheckpointActivationSha256 = WonderlandCheckpointService.ActivationHash(state), Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        data.WonderlandCheckpoints = WonderlandCheckpointService.Seal(data, state);
        Validate(data);
    }
    internal static void ActivateSevenDayRebate(SaveData data, SevenDayRebateState state)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.SevenDayRebateActivationSha256 is not null || data.SevenDayRebate is not null)
            throw new InvalidDataException("Seven-day rebate cannot replace an existing signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Seven-day rebate activation needs independent authority.");
        var next = audit with { SevenDayRebateActivationSha256 = SevenDayRebateService.ActivationHash(state), Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        data.SevenDayRebate = SevenDayRebateService.Seal(data, state);
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        {
            var world = WorldService.ReadSavedWorld(account);
            SevenDayRebateService.RefreshHome(data, world, DateTimeOffset.FromUnixTimeMilliseconds(state.ActivatedAtMs));
            account.World = world.ToByteArray();
        }
        Validate(data);
    }
    internal static void ActivateSourceMine(SaveData data, SourceMineActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.SourceMine is not null) throw new InvalidDataException("Source-mine activation cannot replace an existing signed window.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Source-mine activation needs independent authority.");
        var next = audit with { SourceMine = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        foreach (var account in data.Accounts.Where(row => activation.ExistingRoleIds.Contains(row.AccountId)))
        {
            account.SourceMine = SourceMineService.InitialState();
            var world = WorldService.ReadSavedWorld(account);
            SourceMineService.RefreshHome(data, world, DateTimeOffset.FromUnixTimeMilliseconds(activation.AtMs));
            account.World = world.ToByteArray();
        }
        Validate(data);
    }
    internal static void ActivateZeroPurchase(SaveData data, ZeroPurchaseActivation activation)
    {
        RequireCurrent(data);
        var audit=data.FormationReceiptAudit!;
        if(audit.ZeroPurchase is not null)throw new InvalidDataException("Zero-purchase activation cannot replace an existing signed opening.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("Zero-purchase activation needs independent authority.");
        foreach(var account in data.Accounts.Where(row=>activation.ExistingRoleIds.Contains(row.AccountId)))
            account.ZeroPurchase=new(ZeroPurchaseCatalog.SourceSha256,activation.AtMs,[]);
        var next=audit with{ZeroPurchase=activation,Signature=""};
        data.FormationReceiptAudit=next with{Signature=Convert.ToHexString(AuditSignature(authority,next))};
        Validate(data);
    }
    internal static void ActivateOpeningFund(SaveData data, OpeningFundActivation activation)
    {
        RequireCurrent(data);
        var audit=data.FormationReceiptAudit!;
        if(audit.OpeningFund is not null) throw new InvalidDataException("Opening-fund activation cannot replace a signed activation.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("Opening-fund activation requires independent authority.");
        var next=audit with { OpeningFund=activation, Signature="" };
        data.FormationReceiptAudit=next with { Signature=Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateNightMarketVouchers(SaveData data, VoucherChainActivation activation)
    {
        RequireCurrent(data);
        var audit=data.FormationReceiptAudit!;
        if(audit.NightMarketVouchers is not null) throw new InvalidDataException("Voucher activation cannot replace a signed activation.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("Voucher activation requires independent authority.");
        var next=audit with { NightMarketVouchers=activation, Signature="" };
        data.FormationReceiptAudit=next with { Signature=Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateNightMarketBuffs(SaveData data, NightMarketBuffActivation activation)
    {
        RequireCurrent(data);
        var audit=data.FormationReceiptAudit!;
        if (audit.NightMarketBuffs is not null) throw new InvalidDataException("Night-market Buff activation cannot replace a signed activation.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("Night-market Buff requires independent authority.");
        var next=audit with { NightMarketBuffs=activation, Signature="" };
        data.FormationReceiptAudit=next with { Signature=Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateNightMarket(SaveData data, NightMarketActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.NightMarket is not null) throw new InvalidDataException("Night market activation cannot replace signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Night market requires the independent authority.");
        var next = audit with { NightMarket = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateSausageFeast(SaveData data, SausageFeastActivation activation)
    {
        RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.SausageFeast is not null) throw new InvalidDataException("Copper pavilion activation cannot replace signed activation.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Copper pavilion activation requires the independent authority.");
        var next = audit with { SausageFeast = activation, Signature = "" };
        data.FormationReceiptAudit = next with { Signature = Convert.ToHexString(AuditSignature(authority,next)) };
        Validate(data);
    }
    internal static void ActivateMine(SaveData data,MineActivation activation)
    {
        MineMigration.ValidateActivation(activation);
        var audit=data.FormationReceiptAudit??throw new InvalidDataException("Mine activation needs existing signed audit.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("Mine activation needs existing paired authority.");
        if(audit.Mine is not null||authority.StoreIdentity!=Identity(data)||authority.RegistrySha256!=RegistryHash(audit.LegacyReceipts)||!CryptographicOperations.FixedTimeEquals(AuditSignature(authority,audit),Convert.FromHexString(audit.Signature)))throw new InvalidDataException("Mine activation cannot replace prior activation or change signed history.");
        var next=audit with{Mine=activation,Signature=""};data.FormationReceiptAudit=next with{Signature=Convert.ToHexString(AuditSignature(authority,next))};Validate(data);
    }
    internal static void ActivateTitleAcquisition(SaveData data,TitleAcquisitionActivation activation)
    {
        TitleAcquisitionMigration.ValidateActivation(activation);
        var audit=data.FormationReceiptAudit??throw new InvalidDataException("Title source activation needs the existing signed audit.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("Title source activation needs the independent paired authority.");
        if(audit.TitleAcquisition is not null||authority.StoreIdentity!=Identity(data)||authority.RegistrySha256!=RegistryHash(audit.LegacyReceipts)||!CryptographicOperations.FixedTimeEquals(AuditSignature(authority,audit),Convert.FromHexString(audit.Signature)))throw new InvalidDataException("Title source activation cannot replace activation or prior signed history.");
        var next=audit with{TitleAcquisition=activation,Signature=""};data.FormationReceiptAudit=next with{Signature=Convert.ToHexString(AuditSignature(authority,next))};Validate(data);
    }
    internal static void ActivateTitles(SaveData data,TitleActivation activation)
    {
        TitleMigration.ValidateActivation(activation);
        var audit=data.FormationReceiptAudit??throw new InvalidDataException("Title activation needs the existing signed audit.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("Title activation needs the existing independent authority.");
        if(audit.Titles is not null||authority.StoreIdentity!=Identity(data)||authority.RegistrySha256!=RegistryHash(audit.LegacyReceipts)||!CryptographicOperations.FixedTimeEquals(AuditSignature(authority,audit),Convert.FromHexString(audit.Signature)))throw new InvalidDataException("Title activation cannot replace existing activation or alter signed history.");
        var next=audit with{Titles=activation,Signature=""};data.FormationReceiptAudit=next with{Signature=Convert.ToHexString(AuditSignature(authority,next))};Validate(data);
    }
    internal static void ActivateRecruitU06(SaveData data,RecruitU06Activation activation)
    {
        RecruitU06Migration.ValidateActivation(activation);
        var audit=data.FormationReceiptAudit??throw new InvalidDataException("U06 activation needs the existing signed audit.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("U06 activation needs the existing independent authority.");
        if(audit.RecruitU06 is not null||authority.StoreIdentity!=Identity(data)||authority.RegistrySha256!=RegistryHash(audit.LegacyReceipts)||!CryptographicOperations.FixedTimeEquals(AuditSignature(authority,audit),Convert.FromHexString(audit.Signature)))
            throw new InvalidDataException("U06 activation cannot replace an existing activation or change prior signed history.");
        var next=audit with{RecruitU06=activation,Signature=""};
        data.FormationReceiptAudit=next with{Signature=Convert.ToHexString(AuditSignature(authority,next))};
        Validate(data);
    }
    internal static void ActivatePartnerRecovery(SaveData data,PartnerRecoveryActivation activation)
    {
        RequireCurrent(data);PartnerRecoveryMigration.Validate(activation);
        var audit=data.FormationReceiptAudit!;
        if(audit.PartnerRecovery is not null)throw new InvalidDataException("Partner recovery activation cannot replace an existing signed activation.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("Partner recovery activation requires the existing independent authority.");
        var next=audit with{PartnerRecovery=activation,Signature=""};
        data.FormationReceiptAudit=next with{Signature=Convert.ToHexString(AuditSignature(authority,next))};
        Validate(data);
    }
    public static void RequireLegacy(SaveData data,string key,OperationRecord record)
    {
        var audit=data.FormationReceiptAudit;
        if((data.FormationReceiptRulesVersion!=Version && data.FormationReceiptRulesVersion!=WorldPublicationPolicy.FormationRulesVersion) || data.FormationReceiptAuthority is null || audit is null ||
            !audit.LegacyReceipts.Any(row=>row.OperationKey==key && row.RecordSha256==RecordHash(record)))
            throw new InvalidDataException("This v1 formation receipt has no independently frozen genuine-legacy authorization.");
        var authority=data.FormationReceiptAuthority;
        if(authority.StoreIdentity!=Identity(data) || authority.RegistrySha256!=RegistryHash(audit.LegacyReceipts) ||
            !CryptographicOperations.FixedTimeEquals(AuditSignature(authority,audit),Convert.FromHexString(audit.Signature)))
            throw new InvalidDataException("Legacy formation receipt authorization was modified or replayed from another store.");
    }
    // LocalStore alone binds this to a live draft whose final full audit cannot be skipped.
    internal static void RegisterForStoreFinalAudit(SaveData data, string key, OperationRecord record) =>
        RegisterCurrent(data, key, record);

    internal static void AddCurrent(SaveData data, string key, OperationRecord record)
    {
        RegisterCurrent(data, key, record);
        Validate(data);
    }
    internal static void RegisterFieldFightTransferForStoreFinalAudit(SaveData data, string actionKey, OperationRecord action,
        Func<(string Key, OperationRecord Record)> createTerminal)
    {
        FieldFightService.ValidateOperation(action, actionKey, 259);
        if (action.ReceiptFormat != FieldFightService.Version || action.FieldFightTransaction is not { Battle: { } battle } transaction ||
            Dlhh.FeatureView.V1.ExecuteFeatureActionRequest.Parser.ParseFrom(transaction.Request).Action != "challenge" ||
            DLHH.Protocol.Battle.V1.BattleResult.Parser.ParseFrom(battle.Result).Settlement.Completion != DLHH.Protocol.Battle.V1.BattleCompletionReason.Victory)
            throw new InvalidDataException("Atomic field transfer accepts only an actual protected PVP victory.");
        // Both dependent receipts are signed in append order, then their complete transaction is validated before the store can commit.
        RegisterCurrent(data, actionKey, action);
        var terminal = createTerminal();
        var audit = data.FormationReceiptAudit!;
        FieldFightService.ValidateOperation(terminal.Record, terminal.Key, 0);
        if (terminal.Record.FieldFightEvent is not { Kind: "displaced" } fact || fact.CauseOperationKey != actionKey ||
            terminal.Record.CommittedAtMs != action.CommittedAtMs || fact.EndedSlot.OwnerId == transaction.Owner ||
            transaction.BeforeState.Slots.Single(row => row.AreaType == fact.EndedSlot.AreaType && row.Index == fact.EndedSlot.Index) != fact.EndedSlot ||
            fact.BeforeReceiptCount != audit.CurrentReceipts.Length || fact.BeforeReceiptSha256 != RegistryHash(audit.CurrentReceipts))
            throw new InvalidDataException("Atomic field transfer lost its unique defeated-owner debt or exact signed prefix.");
        RegisterCurrent(data, terminal.Key, terminal.Record);
    }
    internal static void AddRoleCreationCurrent(SaveData data, string key, OperationRecord record)
    {
        byte[] before;
        byte[] cause;
        if (record.TemporaryVipFact is { Kind: "open" } temporaryVip && record.ReceiptFormat == TemporaryVipService.EventFormat)
        {
            TemporaryVipService.ValidateOperation(record, key, 0);
            before = temporaryVip.BeforeAccount;
            cause = temporaryVip.Request;
        }
        else if (record.ZeroPurchaseEvent is { Kind: "open" } zero && record.SourceMineEvent is null && record.ReceiptFormat == ZeroPurchaseService.EventFormat)
        {
            ZeroPurchaseService.ValidateOperation(record, key, 0);
            before = zero.BeforeAccount;
            cause = zero.Cause;
        }
        else if (record.SourceMineEvent is { Kind: "open" } mine && record.ZeroPurchaseEvent is null && record.ReceiptFormat == SourceMineService.EventFormat)
        {
            SourceMineService.ValidateOperation(record, key, 0);
            before = mine.BeforeAccount;
            cause = mine.Cause;
        }
        else throw new InvalidDataException("Atomic role-creation registration accepts only genuine domain-opening events.");
        var snapshot = JsonSerializer.Deserialize<AccountRecord>(before) ?? throw new InvalidDataException("Role-creation opening snapshot is null.");
        var account = WorldService.RequireAccount(data, snapshot.AccountId);
        var request = DLHH.Protocol.Profile.V1.CreateRoleRequest.Parser.ParseFrom(cause);
        if (account.World is null || account.CreationId is not { Length: 16 } || !account.CreationId.AsSpan().SequenceEqual(request.CreationId.Span) ||
            account.CreationRequestHash != Hash(cause) || snapshot.CreationRequestHash != account.CreationRequestHash)
            throw new InvalidDataException("Role-creation opening is not the exact current CreateRole transaction.");
        // All domain openings share one creation transaction; its caller validates them together before commit.
        RegisterCurrent(data, key, record);
    }
    private static void RegisterCurrent(SaveData data,string key,OperationRecord record)
    {
        var audit=data.FormationReceiptAudit??throw new InvalidDataException("New formation receipt has no activated audit.");
        var authority=data.FormationReceiptAuthority??throw new InvalidDataException("New formation receipt has no independent authority.");
        if (!Current(record) || authority.StoreIdentity != Identity(data) || authority.RegistrySha256 != RegistryHash(audit.LegacyReceipts))
            throw new InvalidDataException("New formation receipt cannot replace or reconstruct an existing audited operation.");

        // Only long current registries consistently amortize opening and forking CNG.
        if (OperatingSystem.IsWindows() && audit.CurrentReceipts is { Length: >= NativeAuditForkMinReceipts })
        {
            RegisterCurrentWithWindowsFork(data, audit, authority, key, record);
            return;
        }

        using var previous = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, authority.SigningKey);
        using var appended = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, authority.SigningKey);
        var managedSuffix = BeginAuditAppend(new CanonicalJsonHash.ManagedTarget(previous, appended), audit);
        if (audit.CurrentReceipts is not null) previous.AppendData("]"u8);
        previous.AppendData(managedSuffix.Span);
        var managedRow = VerifyPriorAndCreateRow(data, audit, key, record, previous.GetHashAndReset());
        AppendAuditTail(new CanonicalJsonHash.ManagedTarget(appended, null), audit, managedRow, managedSuffix);
        data.FormationReceiptAudit = audit with
        {
            CurrentReceipts = [.. audit.CurrentReceipts!, managedRow],
            Signature = Convert.ToHexString(appended.GetHashAndReset())
        };
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RegisterCurrentWithWindowsFork(SaveData data, FormationReceiptAudit audit,
        FormationReceiptAuthority authority, string key, OperationRecord record)
    {
        using var native = new WindowsReceiptSha256(authority.SigningKey);
        var target = new CanonicalJsonHash.NativeTarget(native.Append);
        var suffix = BeginAuditAppend(target, audit);
        var row = VerifyPriorAndCreateRow(data, audit, key, record, native.FinishFork("]"u8, suffix.Span));
        AppendAuditTail(target, audit, row, suffix);
        data.FormationReceiptAudit = audit with
        {
            CurrentReceipts = [.. audit.CurrentReceipts, row],
            Signature = Convert.ToHexString(native.Finish())
        };
    }

    private static LegacyFormationReceipt VerifyPriorAndCreateRow(SaveData data, FormationReceiptAudit audit, string key,
        OperationRecord record, byte[] prior)
    {
        if (!CryptographicOperations.FixedTimeEquals(prior, Convert.FromHexString(audit.Signature)) ||
            audit.CurrentReceipts!.Any(row=>row.OperationKey==key) || !data.Operations.TryGetValue(key,out var current) ||
            (!ReferenceEquals(current,record) && RecordHash(current)!=RecordHash(record)))
            throw new InvalidDataException("New formation receipt cannot replace or reconstruct an existing audited operation.");
        GuildWarIncome.Capture(data,record);
        var parts=key.Split('/');
        var command=record.P3cHomeCrossReceipt is { } p3c && parts[1] == $"cross.{p3c.Feature}" || CrossFoundationService.IsMirrorNamespace(parts[1]) && CrossFoundationService.IsMirrorReceipt(record) || parts[1]==CrossFieldFightService.CrossEventNamespace && record.ReceiptFormat==CrossFieldFightService.CrossEventFormat || parts[1]==TemporaryVipService.EventNamespace && record.ReceiptFormat==TemporaryVipService.EventFormat || parts[1]==TianMaRacingRules.SettleEventNamespace && record.ReceiptFormat==TianMaRacingRules.SettleEventVersion || parts[1]==FieldFightService.EventNamespace && record.ReceiptFormat==FieldFightService.EventFormat || parts[1]==SourceMineService.EventNamespace && record.ReceiptFormat==SourceMineService.EventFormat || parts[1]==ZeroPurchaseService.EventNamespace && record.ReceiptFormat==ZeroPurchaseService.EventFormat || parts[1]==ArenaService.PeakRoadEventNamespace && ArenaService.IsPeakRoadEvent(record) || parts[1]==ArenaService.GodKingEventNamespace && record.ReceiptFormat==ArenaService.GodKingEventFormat || parts[1]==ArenaService.RulerEventNamespace && record.ReceiptFormat==ArenaService.RulerEventFormat || parts[1]==MineService.WeeklyNamespace && record.ReceiptFormat==MineService.WeeklyFormat || parts[1]==ForbiddenService.PatrolSystemNamespace && record.ReceiptFormat==ForbiddenService.PatrolEventFormat || parts[1]==ForbiddenService.SweepStepNamespace && record.ReceiptFormat==ForbiddenService.SweepStepFormat ? (ushort)0 : ushort.Parse(parts[1]);
        return new LegacyFormationReceipt(ulong.Parse(parts[0]), command, key, RecordHash(record));
    }

    private static void AppendAuditTail<TTarget>(TTarget target, FormationReceiptAudit audit, LegacyFormationReceipt row, ReadOnlyMemory<byte> suffix)
        where TTarget : struct, CanonicalJsonHash.ITarget
    {
        if (audit.CurrentReceipts.Length != 0) target.Append(","u8);
        CanonicalJsonHash.Append(target, row);
        target.Append("]"u8);
        target.Append(suffix.Span);
    }

    private static ReadOnlyMemory<byte> BeginAuditAppend<TTarget>(TTarget target, FormationReceiptAudit audit)
        where TTarget : struct, CanonicalJsonHash.ITarget
    {
        // The typed skeleton retains the serializer's actual field order, escaping and optional metadata.
        var skeleton = JsonSerializer.SerializeToUtf8Bytes(audit with { LegacyReceipts = [], CurrentReceipts = [], Signature = "" });
        var reader = new Utf8JsonReader(skeleton);
        var legacy = ArrayStart(ref reader, nameof(FormationReceiptAudit.LegacyReceipts));
        var current = ArrayStart(ref reader, nameof(FormationReceiptAudit.CurrentReceipts));

        target.Append(skeleton.AsSpan(0, legacy));
        CanonicalJsonHash.Append(target, audit.LegacyReceipts);
        target.Append(skeleton.AsSpan(legacy + 2, current - legacy - 2));
        CanonicalJsonHash.Append(target, audit.CurrentReceipts, leaveArrayOpen: audit.CurrentReceipts is not null);
        return skeleton.AsMemory(current + 2);

        static int ArrayStart(ref Utf8JsonReader reader, string name)
        {
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1 || !reader.ValueTextEquals(name))
                    continue;
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) break;
                int start = checked((int)reader.TokenStartIndex);
                if (reader.Read() && reader.TokenType == JsonTokenType.EndArray && reader.BytesConsumed == start + 2)
                    return start;
                break;
            }
            throw new InvalidDataException("Canonical audit skeleton lacks its empty " + name + " array.");
        }
    }
    internal static void RequireOpenAuthority(SaveData data)
    {
        if((data.FormationReceiptRulesVersion==Version || data.FormationReceiptRulesVersion==WorldPublicationPolicy.FormationRulesVersion) && data.FormationReceiptAuthority is null)
            throw new InvalidDataException("The explicit formation authority file is missing; import the save together with its original authority anchor.");
    }
    private static bool Hex(string? text)=>text is {Length:64} && text.All(char.IsAsciiHexDigit);
}
