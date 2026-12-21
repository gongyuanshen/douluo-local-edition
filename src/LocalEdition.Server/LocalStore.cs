using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class SaveData
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AdminNoticeState? AdminNotices { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalLoginAnnouncementState? LoginAnnouncements { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, OperatorMailJob>? OperatorMail { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, OperatorMailCycle>? OperatorMailCycles { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TemporaryVipActivation? TemporaryVipActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FieldFightState? FieldFight { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WonderlandCheckpointState? WonderlandCheckpoints { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SevenDayRebateState? SevenDayRebate { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HorseRacingState? HorseRacing { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HorseRacingPhase2State? HorseRacingPhase2 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TianMaRacingState? TianMaRacing { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FunAnswerState? FunAnswer { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LuckyCarnivalState? LuckyCarnival { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WeekTargetWorldState? WeekTarget { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GroupDupWorldState? GroupDup { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GroupDupMatchWorldState? GroupDupMatch { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GroupDupWeekMailWorldState? GroupDupWeekMail { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GroupDupPurchaseActivation? GroupDupPurchaseActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GroupDupTitleActivation? GroupDupTitleActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendWorldState? DragonLegend { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendPurchaseActivation? DragonLegendPurchaseActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendShopActivation? DragonLegendShopActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendWeekMailWorldState? DragonLegendWeekMail { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendTitleActivation? DragonLegendTitleActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendTeamP2bActivation? DragonLegendTeamP2bActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendBotFillActivation? DragonLegendBotFillActivation { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildWarWorldState? GuildWar {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildBossRewardWorldState? GuildBossRewards { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public WorldBossGuildWorldState? WorldBossGuild { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildBossWorldState? GuildBoss { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildDungeonResetWorldState? GuildDungeonReset { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildDungeonTreasureWorldState? GuildDungeonTreasure { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildDungeonChapterRewardWorldState? GuildDungeonChapterRewards { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildTimedShopWorldState? GuildTimedShop { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildDungeonWorldState? GuildDungeon { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenDailyActivation? ForbiddenDailyActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SignInAdvancedActivation? SignInAdvancedActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PremiumRouletteActivation? PremiumRouletteActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PremiumRouletteActivation? WeekendRouletteActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PremiumRouletteActivation? WeekendDiamondRouletteActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LevelGiftExchangeState? LevelGiftExchange { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MedalShopState? MedalShop { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ShrekAcademySaveState? ShrekAcademy { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScopedPurchaseLocalState? ScopedLimits { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PremiumRouletteActivation? LevelGiftDiamondActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DailyDungeonActivation? DailyDungeon { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PeakRoadActivation? PeakRoad { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildResearchWorldState? GuildResearch { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildEconomyWorldState? GuildEconomy { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildWorldState? Guilds { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ChatWorldState? Chat { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public UserBarrageWorldState? UserBarrages { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GodKingWorldState? GodKing { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ArenaRulerWorld? Ruler { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public WorldBossWorldState? WorldBosses { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public FriendEnergyState? FriendEnergy { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SeaTrialRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorldPublicationState? PublicationState { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenWorldState? Forbidden {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? FormationReceiptRulesVersion {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public FormationReceiptAudit? FormationReceiptAudit {get;set;}
    [JsonIgnore]
    internal FormationReceiptAuthority? FormationReceiptAuthority {get;set;}

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? DependencyRuleVersion{get;set;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArenaWorldState? Arena { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MidasRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SoulBoneRobSaveState? SoulBoneRob { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BeastWorldState? Beasts { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BeastActivationAudit? BeastActivation { get; set; }
    public required int SchemaVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResourceRulesVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResourceMigrationAudit? ResourceMigration { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecoveryRulesVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecoveryActivationAudit? RecoveryActivation { get; set; }
    public required ulong NextAccountId { get; set; }
    public required byte[] TicketSigningKey { get; set; }
    public required List<AccountRecord> Accounts { get; set; }
    public required Dictionary<string, OperationRecord> Operations { get; set; }
}

public sealed class AccountRecord
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FoeInvasionProgress? FoeInvasions { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OperatorMailRoleCreatedAtMs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonTreasureAccountState? DragonTreasure { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WeekTargetAccountState? WeekTarget { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TemporaryVipAccountState? TemporaryVip { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceMineAccountState? SourceMine { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClaimCenterAccountState? ClaimCenter { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ZeroPurchaseAccountState? ZeroPurchase { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpeningFundAccountState? OpeningFund { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MonthCardAccountState? MonthCard { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ulong VoucherBalance { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrivilegeInvestmentAccountState? PrivilegeInvestment { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupDupRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupDupMatchRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupDupWeekMailRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupDupPurchaseRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupDupTitleRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DragonLegendRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DragonLegendPurchaseRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DragonLegendShopRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DragonLegendWeekMailRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DragonLegendTitleRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DragonLegendTeamP2bRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildBossRewardRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? WorldBossGuildRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildBossRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildWarRuleVersion {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildDungeonResetRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildDungeonTreasureRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildDungeonChapterRewardRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildTimedShopRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildDungeonRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ForbiddenDailyRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildResearchRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? GuildEconomyRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public MineAccountState? Mine {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public TitleAcquisitionProgress? TitleAcquisition {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public TitleState? Titles {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? FriendEnergyRuleVersion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public RecruitU06Progress? RecruitU06 {get;set;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SeaTrialProgress? SeaTrial { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public SoulCoreProgress? SoulCore {get;set;}
    // Observed only by this authenticated role's actual world interaction.
    // Absent historical observations stay unknown until that role connects.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? ObservedWorldInteractionAtMs { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenAccountState? Forbidden {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public SixBoxDependencyProgress? Dependencies{get;set;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HiddenWeaponAccountState? HiddenWeaponState { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? NextSoulToolInstanceId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<ulong,SoulToolInvestment>? SoulToolInvestments { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DivineWingState? DivineWingState { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SoulWeaponState? SoulWeaponState { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DressState? DressState { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeartMethodProgress? HeartMethods { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArenaEnrollment? Arena { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MidasProgress? Midas { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SoulBoneRobAccountState? SoulBoneRob { get; set; }
    public required ulong AccountId { get; set; }
    public required string Username { get; set; }
    public required byte[] PasswordSalt { get; set; }
    public required byte[] PasswordHash { get; set; }
    public required byte[] ResumeCredential { get; set; }
    public required byte[] RegistrationId { get; set; }
    public required string RegistrationRequestHash { get; set; }
    public byte[]? CreationId { get; set; }
    public string? CreationRequestHash { get; set; }
    public byte[]? World { get; set; }
    // B08: handbook reward keys (faction*10+color) and hall-of-fame worship/message state; absent on accounts that never used them.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<uint>? ClaimedHandbookRewardKeys { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HallOfFameProgress? HallOfFame { get; set; }
    // Every partner definition this role ever owned, written once a definition would otherwise leave the handbook (mirror, material, recovery).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<uint>? DiscoveredHandbookDefinitions { get; set; }
    public byte[]? PartnerState { get; set; }
    // Created in the first ordinary-partner transaction; legacy single-protagonist saves retain their exact JSON shape.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? NextHeroInstanceId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? NextEquipmentInstanceId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? NextSoulBoneInstanceId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<ulong, SoulBoneInvestment>? SoulBoneInvestments { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AncientRuinsAccountState? AncientRuins { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<uint, PrivateShopState>? PrivateShops { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BeastDayState? BeastDay { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BeastAutoSettingsState? BeastAutoSettings { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<ulong, EquipmentInvestment>? EquipmentInvestments { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<ulong,ulong>? EquipmentPaidCursors { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<ulong, TrainingInvestment>? TrainingInvestments { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<ulong, PromotionInvestment>? PromotionInvestments { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? LevelGiftClaimedMask { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SignInProgress? SignInState { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SignInProgress? AdvancedSignInState { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DailyTaskState? DailyTasks { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ulong DivinityAvailableExperience { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public uint DivinityFailedAttempts { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProtagonistOffensiveAura { get; set; }
}

public sealed partial class OperationRecord
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SocialMailReceipt? SocialMail { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public P3cHomeCrossReceipt? P3cHomeCrossReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PeakArenaHomeTxReceipt? PeakArenaHomeTx { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HegemonyHomeActionReceipt? HegemonyHomeAction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonTreasureReceipt? DragonTreasureReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TemporaryVipFact? TemporaryVipFact { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SevenDayRebateClaim? SevenDayRebateClaim { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FoeBattleFact? FoeBattle { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FieldFightTransaction? FieldFightTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FieldFightEvent? FieldFightEvent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WonderlandCheckpointTransaction? WonderlandCheckpointTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HorseRacingBet? HorseRacingBet { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HorseRacingExtra? HorseRacingExtra { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TianMaRacingBetFact? TianMaRacingBet { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TianMaRacingExtraFact? TianMaRacingExtra { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TianMaRacingSettleEventFact? TianMaRacingSettleEvent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FunAnswerReceipt? FunAnswerReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GroupDupReceipt? GroupDupReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendReceipt? DragonLegendReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildWarIncomePrefix? GuildWarIncomePrefix {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildBossRewardReceipt? GuildBossRewardReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildBossReceipt? GuildBossReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildWarReceipt? GuildWarReceipt {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildDungeonResetReceipt? GuildDungeonResetReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildDungeonTreasureReceipt? GuildDungeonTreasureReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildDungeonChapterRewardReceipt? GuildDungeonChapterRewardReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildTimedShopReceipt? GuildTimedShopReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildDungeonReceipt? GuildDungeonReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public MineWeeklyReceipt? MineWeeklyReceipt {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public MineReceipt? MineReceipt {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public TitleAcquisitionReceipt? TitleAcquisitionReceipt {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public TitleAcquisitionWin? TitleAcquisitionWin {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public TitleReceipt? TitleReceipt {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public FriendEnergyReceipt? FriendEnergyReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public TitleBadgeReceipt? TitleBadgeReceipt {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public TitleEconomicAudit? TitleEconomy {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public TitleCombatContext? TitleContext {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public RecruitU06Receipt? RecruitU06Receipt {get;set;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SeaTrialReceipt? SeaTrialReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DailyDungeonReceipt? DailyDungeonReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PeakRoadReceipt? PeakRoadReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public PartnerRecoveryReceipt? PartnerRecovery {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public PartnerInvestmentProof? PartnerInvestment {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public SoulCoreReceipt? SoulCoreReceipt {get;set;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenSweepPlan? ForbiddenSweepPlan { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenSweepStep? ForbiddenSweepStep { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenPrivilegeSweepAudit? PrivilegeSweepAudit { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenPatrolEventReceipt? ForbiddenPatrolEvent { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenFriendReceipt? ForbiddenFriendReceipt {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ForbiddenRuleVersion {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ForbiddenSourceSha256 {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenReceipt? ForbiddenReceipt {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? DependencyRuleVersion{get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? DependencySourceSha256{get;set;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HiddenWeaponRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HiddenWeaponSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HiddenWeaponBattleSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HiddenWeaponPolicySha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArenaRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArenaSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ArenaReceipt? ArenaReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MidasRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MidasSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MidasDrawAudit? MidasDraw { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MemoryRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MemorySourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DivinityRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DivinitySourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SoulBoneRobRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SoulBoneRobSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EliteRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EliteSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SoulBoneRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SoulBoneSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrivateShopRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrivateShopSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrivateShopAudit? PrivateShopAudit { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BeastRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BeastSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BeastDiscoveryReceipt? BeastDiscovery { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EquipmentRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EquipmentSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DropRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DropSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? DropAudit { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NormalShopRuleVersion { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TemporaryVipSupplyPurchase? TemporaryVipSupplyPurchase { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PermanentDressSupplyPurchase? PermanentDressSupplyPurchase { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TimedDressSupplyPurchase? TimedDressSupplyPurchase { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LuckyDrawSupplyPurchase? LuckyDrawSupplyPurchase { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FestivalSendSupplyPurchase? FestivalSendSupplyPurchase { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FestivalSendUseReceipt? FestivalSendUseReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FestivalCandyUseReceipt? FestivalCandyUseReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LuckyDrawTransaction? LuckyDrawTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LuckyDrawBoxUseReceipt? LuckyDrawBoxUseReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LuckyDrawStageDropAudit? LuckyDrawStageDrop { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NormalShopSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TaskRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TaskSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecruitRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecruitSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SignInRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SignInSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SignInAdvancedClaim? SignInAdvancedClaim { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PremiumRouletteDraw? PremiumRouletteDraw { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WeekendRouletteDraw? WeekendRouletteDraw { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WeekendDiamondRouletteDraw? WeekendDiamondRouletteDraw { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LevelGiftExchangePurchase? LevelGiftExchangePurchase { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LevelGiftDiamondPurchase? LevelGiftDiamondPurchase { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SausageFeastClaim? SausageFeastClaim { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FestivalExchangeTransaction? FestivalExchangeTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FestivalSpecialRewardAudit? FestivalDrop { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NightMarketTransaction? NightMarketTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NightMarketBuffTransaction? NightMarketBuffTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MonthCardTransaction? MonthCardTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VoucherRedemptionTransaction? VoucherRedemptionTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VoucherCommerceTransaction? VoucherCommerce { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrivilegeInvestmentTransaction? PrivilegeInvestmentTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NightMarketVoucherTransaction? NightMarketVoucherTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpeningFundTransaction? OpeningFundTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceMineTransaction? SourceMineTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SourceMineEvent? SourceMineEvent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClaimCenterTransaction? ClaimCenterTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ZeroPurchaseTransaction? ZeroPurchaseTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ZeroPurchaseEvent? ZeroPurchaseEvent { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ZeroPurchaseMailClaim? ZeroPurchaseMailClaim { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MailRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MailSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MapBoxRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MapBoxSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShopRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShopSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LevelGiftRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LevelGiftSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InventoryRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InventorySourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RandomBoxDrawAudit? RandomBoxDraw { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResourceRuleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResourceSourceSha256 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReceiptFormat { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DivineWingBattleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SoulWeaponBattleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DressBattleVersion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AncientRuinsReceipt? AncientRuinsReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatReceipt? ChatReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public UserBarrageReceipt? UserBarrageReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuildReceipt? GuildReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildEconomyReceipt? GuildEconomyReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildResearchReceipt? GuildResearchReceipt { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildResearchEffectContext? GuildResearchContext { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public GuildResearchIncomeAudit? GuildResearchIncome { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GodKingReceipt? GodKingReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonTreasureRankClaimReceipt? DragonTreasureRankReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossHomeMirrorReceipt? CrossMirrorReceipt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GroupDupCrossSettlementReceipt? GroupDupCrossSettlement { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SeaTrialTeamHomeSettlementReceipt? SeaTrialTeamSettlement { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossDragonLegendMirrorReceipt? CrossDragonLegendMirror { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossFieldFightTransaction? CrossFieldFightTransaction { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossFieldFightEvent? CrossFieldFightEvent { get; set; }
    public required string RequestSha256 { get; set; }
    public required byte[] Response { get; set; }
    public required long CommittedAtMs { get; set; }
}

public sealed partial class LocalStore
{
    private const int LegacySchemaVersion = 1;
    private const int ProgressSchemaVersion = 2;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly JsonSerializerOptions SaveWriteJson = new(Json) { DefaultBufferSize = 256 * 1024 };
    private readonly object _gate = new();
    private readonly object _clockGate = new();
    private readonly object _paidHistoryGate = new();
    private int _activeMutationThreadId = -1;
    private SaveData? _activeDraft;
    private bool? _activeShopPreludeChanged;
    private bool _crossBatchInvalidated;
    private readonly string _path;
    private readonly SaveCheckpointStorage? _checkpoints;
    internal string SavePath => _path;
    internal object SyncGate => _gate;
    // _data mirrors _published.Data for existing diagnostic/reflection inspection; readers consume _published atomically.
    private SaveData _data;
    private PublishedState _published;
    private DateTimeOffset? _timedDressAcceptedAt;
    private DateTimeOffset? _timedDressBoundaryAt;
    private DateTimeOffset? _lastTimedDressBusinessAt;
    [ThreadStatic] private static ActiveCapture? _threadCapture;

    private sealed class ActiveCapture(LocalStore store, SaveData root, DateTimeOffset? timedDressCaptureAt, ActiveCapture? previous)
    {
        public readonly LocalStore Store = store;
        public readonly SaveData Root = root;
        public readonly DateTimeOffset? TimedDressCaptureAt = timedDressCaptureAt;
        public readonly ActiveCapture? Previous = previous;
    }

    private sealed class PublishedState
    {
        public readonly SaveData Data;
        public readonly object Version;
        public readonly bool HasTimedDress;
        public readonly ConcurrentDictionary<ulong, ulong> ValidatedTemporaryVipReady = new();
        private readonly object _expiryBoundaryGate = new();
        private bool _expiryBoundaryComputed;
        private long? _expiryBoundaryAtSeconds;

        public PublishedState(SaveData data, object version)
        {
            Data = data;
            Version = version;
            HasTimedDress = data.Accounts.Any(account => account.DressState?.Timed is not null);
        }

        public long? GetOrComputeTimedDressExpiryBoundary(long observedSeconds)
        {
            if (Volatile.Read(ref _expiryBoundaryComputed))
                return _expiryBoundaryAtSeconds;
            lock (_expiryBoundaryGate)
            {
                if (_expiryBoundaryComputed)
                    return _expiryBoundaryAtSeconds;
                var boundary = DressService.FindTimedExpiryBoundary(Data, observedSeconds);
                if (boundary is null || boundary > observedSeconds)
                {
                    _expiryBoundaryAtSeconds = boundary;
                    Volatile.Write(ref _expiryBoundaryComputed, true);
                }
                return boundary;
            }
        }
    }

    private bool IsCurrentThreadInMutation() =>
        Volatile.Read(ref _activeMutationThreadId) == Environment.CurrentManagedThreadId;

    private bool IsCurrentThreadInCapture()
    {
        for (var current = _threadCapture; current is not null; current = current.Previous)
            if (ReferenceEquals(current.Store, this)) return true;
        return false;
    }

    private bool IsCurrentThreadInMutationOrCapture() =>
        IsCurrentThreadInMutation() || IsCurrentThreadInCapture();

    internal DateTimeOffset TimedDressMutationTime() => IsCurrentThreadInMutation() && _timedDressAcceptedAt is { } at
        ? at
        : throw new InvalidOperationException("Timed dress accepted time requires its active store transaction.");

    private DateTimeOffset TimedDressBusinessTime(bool hasTimedDress)
    {
        lock (_clockGate)
        {
            var clock = _timedDressClock ?? throw new InvalidOperationException("Timed dress business requires explicitly bound clock.");
            var at = clock.GetUtcNow();
            if (hasTimedDress)
            {
                if (_lastTimedDressBusinessAt is { } previous && at < previous)
                    throw new DurableClockBehindException("Timed dress observed clock", at.ToUnixTimeMilliseconds(),
                        previous.ToUnixTimeMilliseconds());
                _lastTimedDressBusinessAt = at;
            }
            return at;
        }
    }
    private TimeProvider? _timedDressClock;
    private Action<SaveData, DateTimeOffset>? _timedDressSettlement;
    internal bool BindTimedDressClock(TimeProvider clock, Action<SaveData, DateTimeOffset> settlement)
    {
        lock (_clockGate)
        {
            if (_timedDressClock is not null && !ReferenceEquals(_timedDressClock, clock)) throw new InvalidOperationException("Conflicting timed dress business clock.");
            _timedDressSettlement = settlement;
            Volatile.Write(ref _timedDressClock, clock);
            return true;
        }
    }
    internal bool HasAutomaticSettlementWork()
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);
        return HasAutomaticSettlementWorkFor(state);
    }

    private bool HasAutomaticSettlementWorkLocked() => HasAutomaticSettlementWorkFor(_published);

    private bool HasAutomaticSettlementWorkFor(PublishedState state)
    {
        if (state.Data.TemporaryVipActivation is not null)
        {
            var now = TemporaryVipBusinessTime();
            TemporaryVipService.ValidateBusinessTime(state.Data, now, state.ValidatedTemporaryVipReady);
            if (TemporaryVipService.HasDue(state.Data, now)) return true;
        }
        if (!state.HasTimedDress) return false;
        var at = (Monitor.IsEntered(_gate) ? _timedDressBoundaryAt : null) ?? TimedDressBusinessTime(hasTimedDress: true);
        return HasTimedDressExpiry(state, at);
    }

    private static bool HasTimedDressExpiry(PublishedState state, DateTimeOffset at)
    {
        DressService.ValidateTimedTime(state.Data, at);
        var seconds = at.ToUnixTimeSeconds();
        return state.GetOrComputeTimedDressExpiryBoundary(seconds) is { } boundary && boundary <= seconds;
    }

    internal void SettleTimedDressBeforeBusiness()
    {
        if (Monitor.IsEntered(_gate))
        {
            _ = SettleTimedDressLocked();
            return;
        }
        var state = Volatile.Read(ref _published);
        var clock = Volatile.Read(ref _timedDressClock);
        if (clock is null)
        {
            if (state.HasTimedDress) throw new InvalidOperationException("Timed dress business requires explicit bound clock.");
            return;
        }
        if (IsCurrentThreadInMutationOrCapture()) throw new InvalidOperationException("Timed dress preparation cannot reenter mutation.");
        var at = TimedDressBusinessTime(state.HasTimedDress);
        if (!state.HasTimedDress || !HasTimedDressExpiry(state, at)) return;
        lock (_gate)
            _ = SettleTimedDressLocked();
    }

    private DateTimeOffset? SettleTimedDressLocked()
    {
        var state = _published;
        var clock = Volatile.Read(ref _timedDressClock);
        if (clock is null)
        {
            if (state.HasTimedDress) throw new InvalidOperationException("Timed dress business requires explicit bound clock.");
            return null;
        }
        if (IsCurrentThreadInMutationOrCapture()) throw new InvalidOperationException("Timed dress preparation cannot reenter mutation.");
        var at = TimedDressBusinessTime(state.HasTimedDress);
        if (state.HasTimedDress && HasTimedDressExpiry(state, at))
        {
            _timedDressBoundaryAt = at;
            try { CommitCore(_ => true); }
            finally { _timedDressBoundaryAt = null; }
        }
        return at;
    }
    private TimeProvider? _temporaryVipClock;
    private DateTimeOffset? _temporaryVipAcceptedAt;

    internal DateTimeOffset TemporaryVipMutationTime()
    {
        if (!Monitor.IsEntered(_gate) || !IsCurrentThreadInMutation() || _temporaryVipAcceptedAt is not { } accepted)
            throw new InvalidOperationException("Temporary-VIP accepted time is available only inside its active store mutation.");
        return accepted;
    }

    internal void BindTemporaryVipClock(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        lock (_clockGate)
        {
            if (_temporaryVipClock is not null && !ReferenceEquals(_temporaryVipClock, clock))
                throw new InvalidOperationException("A store cannot bind conflicting temporary-VIP business clocks.");
            Volatile.Write(ref _temporaryVipClock, clock);
        }
    }
    private DateTimeOffset TemporaryVipBusinessTime() => (Volatile.Read(ref _temporaryVipClock) ?? throw new InvalidOperationException("Activated temporary-VIP business access requires an explicitly bound TimeProvider.")).GetUtcNow();
    internal void SettleTemporaryVipBeforeBusiness()
    {
        if (Monitor.IsEntered(_gate))
        {
            SettleTemporaryVipLocked();
            return;
        }
        var state = Volatile.Read(ref _published);
        if (state.Data.TemporaryVipActivation is null) return;
        if (IsCurrentThreadInMutationOrCapture()) throw new InvalidOperationException("Temporary-VIP business preparation cannot reenter an active mutation/capture.");
        ValidateAuthorityOnDisk(state.Data);
        var now = TemporaryVipBusinessTime();
        TemporaryVipService.ValidateBusinessTime(state.Data, now, state.ValidatedTemporaryVipReady);
        if (!TemporaryVipService.HasDue(state.Data, now)) return;
        lock (_gate)
            SettleTemporaryVipLocked();
    }

    private void SettleTemporaryVipLocked()
    {
        var state = _published;
        if (state.Data.TemporaryVipActivation is null) return;
        if (IsCurrentThreadInMutationOrCapture()) throw new InvalidOperationException("Temporary-VIP business preparation cannot reenter an active mutation/capture.");
        ValidateAuthorityOnDisk(state.Data);
        var now = TemporaryVipBusinessTime();
        TemporaryVipService.ValidateBusinessTime(state.Data, now, state.ValidatedTemporaryVipReady);
        if (TemporaryVipService.HasDue(state.Data, now)) CommitCore(_ => true);
    }

    private (PublishedState State, DateTimeOffset? TimedDressPreparedAt) PrepareBusinessRead()
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);

        var needsSettlement = false;
        if (state.Data.TemporaryVipActivation is not null)
        {
            if (IsCurrentThreadInMutationOrCapture())
                throw new InvalidOperationException("Temporary-VIP business preparation cannot reenter an active mutation/capture.");
            var vipNow = TemporaryVipBusinessTime();
            TemporaryVipService.ValidateBusinessTime(state.Data, vipNow, state.ValidatedTemporaryVipReady);
            if (TemporaryVipService.HasDue(state.Data, vipNow))
                needsSettlement = true;
        }

        DateTimeOffset? timedDressAt = null;
        if (!needsSettlement)
        {
            var timedDressClock = Volatile.Read(ref _timedDressClock);
            if (timedDressClock is null)
            {
                if (state.HasTimedDress)
                    throw new InvalidOperationException("Timed dress business requires explicit bound clock.");
            }
            else
            {
                if (IsCurrentThreadInMutationOrCapture())
                    throw new InvalidOperationException("Timed dress preparation cannot reenter mutation.");
                timedDressAt = TimedDressBusinessTime(state.HasTimedDress);
                if (state.HasTimedDress && HasTimedDressExpiry(state, timedDressAt.Value))
                    needsSettlement = true;
            }
        }

        if (!needsSettlement)
            return (state, timedDressAt);

        lock (_gate)
        {
            ValidateAuthorityOnDisk(_published.Data);
            SettleTemporaryVipLocked();
            var settledDressAt = SettleTimedDressLocked();
            return (_published, settledDressAt);
        }
    }

    private LocalStore(string path, SaveData data, SaveCheckpointStorage? checkpoints = null)
    {
        _path = Path.GetFullPath(path);
        _checkpoints = checkpoints;
        ActivityReceiptReadIndex.Publish(data);
        _data = data;
        _published = new PublishedState(data, new object());
    }

    public static LocalStore Create(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        if (File.Exists(fullPath)) throw new IOException("The save already exists; initialization cannot replace it.");
        var authorityPath = fullPath + FormationReceiptPolicy.AuthoritySuffix;
        if (File.Exists(authorityPath))
            throw new IOException($"A save authority file exists without its save: {authorityPath}. Restore the matching save before opening it; initialization did not modify either file.");
        var data = new SaveData
        {
            SchemaVersion = LegacySchemaVersion,
            Forbidden=ForbiddenService.NewWorld(),
            DependencyRuleVersion=SixBoxDependencyCatalog.Version,
            MidasRuleVersion = MidasCatalog.Version,
            Arena = ArenaService.NewWorld(),
            Beasts = BeastService.NewWorld(),
            WorldBosses = WorldBossService.NewWorld(0, new string('0',64)),
            SoulBoneRob = SoulBoneRobService.NewWorld(),
            ResourceRulesVersion = BanxiaResourceCatalog.Version,
            RecoveryRulesVersion = ResourceRecovery.Version,
            NextAccountId = 1,
            TicketSigningKey = RandomNumberGenerator.GetBytes(32),
            Accounts = [],
            Operations = []
        };
        var authority=FormationReceiptPolicy.NewAuthority(data,[]);
        data.FormationReceiptRulesVersion=FormationReceiptPolicy.Version;
        data.FormationReceiptAudit=FormationReceiptPolicy.Audit(data,authority,null,0,[],null);
        data.FormationReceiptAuthority=authority;
        FormationReceiptPolicy.ActivatePartnerRecovery(data,new(PartnerRecoveryService.Version,"NewStore",0,null,null,null));
        FormationReceiptPolicy.ActivateRecruitU06(data,new(RecruitU06Catalog.Version,"NewStore",0,null,null,null));
        FormationReceiptPolicy.WriteAuthority(fullPath,authority);
        try { WriteSnapshot(fullPath, data, create: true); }
        catch (Exception error)
        {
            StoreSnapshotWrite.DeleteAfterFailure(authorityPath, error);
            throw;
        }
        return new LocalStore(fullPath, data);
    }

    public static LocalStore Open(string path)
    {
        path = Path.GetFullPath(path);
        var wire = File.ReadAllBytes(path);
        var authority = FormationReceiptPolicy.LoadAuthority(path);
        if (!SaveCheckpointStorage.IsPointer(wire)) return new LocalStore(path, ValidateSnapshot(wire, authority, true));
        var checkpoints = SaveCheckpointStorage.Open(path, wire, authority ??
            throw new InvalidDataException("Checkpoint storage requires its independent formation authority."));
        var dictionary = checkpoints.HistoryDictionary;
        var data = DecodeAndValidateSnapshot(checkpoints.Snapshot.Span, authority, true, dictionary is null ? Json : HistoryOptions(dictionary));
        if (dictionary is not null) RecordHashMemo.BindOpened(data, dictionary);
        return new LocalStore(path, data, checkpoints);
    }

    internal bool UsesCheckpointStorage => _checkpoints is not null;

    internal static void ActivateCheckpointStorage(string path, string expectedSha256)
    {
        var store = Open(path);
        var root = store.PrepareCheckpointActivation(expectedSha256);
        StoreSnapshotWrite.Publish(store._path, create: false, file => file.Write(root));
    }

    internal void StageCheckpointActivation(string stage, string expectedSha256)
    {
        var root = PrepareCheckpointActivation(expectedSha256);
        using var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(root); file.Flush(flushToDisk: true);
    }

    private byte[] PrepareCheckpointActivation(string expectedSha256)
    {
        lock (_gate)
        {
            if (_checkpoints is not null) throw new InvalidOperationException("This home already uses checkpoint storage.");
            ValidateAuthorityOnDisk();
            RequireNoPendingCrossBatch(_path, _data);
            var bytes = File.ReadAllBytes(_path);
            if (!string.Equals(FormationReceiptPolicy.Hash(bytes), expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Checkpoint activation requires the exact backed-up legacy snapshot SHA256.");
            var authority = _data.FormationReceiptAuthority ??
                throw new InvalidDataException("Checkpoint activation requires an existing independent formation authority.");
            _ = ValidateSnapshot(bytes, authority, true);
            return SaveCheckpointStorage.StageActivation(_path, bytes, authority);
        }
    }

    internal int PruneCheckpointSegments()
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            RequireNoPendingCrossBatch(_path, _data);
            return (_checkpoints ?? throw new InvalidOperationException("This home does not use checkpoint storage.")).Prune();
        }
    }

    public static SaveData ValidateSnapshot(byte[] snapshot)=>ValidateSnapshot(snapshot,null,false);
    public SaveData ValidateOwnedSnapshot(byte[] snapshot)=>ValidateSnapshot(snapshot,_data.FormationReceiptAuthority,true);
    internal static SaveData ValidateSnapshot(ReadOnlySpan<byte> snapshot,FormationReceiptAuthority? authority,bool requireAuthority)
        => DecodeAndValidateSnapshot(snapshot, authority, requireAuthority, Json);

    private static SaveData DecodeAndValidateSnapshot(ReadOnlySpan<byte> snapshot, FormationReceiptAuthority? authority, bool requireAuthority, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize<SaveData>(snapshot, options)
            ?? throw new InvalidDataException("Save file contains null instead of a snapshot.");
        if (data.SchemaVersion is not (LegacySchemaVersion or ProgressSchemaVersion))
            throw new InvalidDataException($"Unsupported local save schema version {data.SchemaVersion}.");
        if (data.NextAccountId == 0 || data.TicketSigningKey is not { Length: 32 } ||
            data.Accounts is null || data.Operations is null ||
            data.Accounts.Any(account => account is null) || data.Operations.Values.Any(operation => operation is null))
            throw new InvalidDataException("Save header or account collections are invalid.");
        data.FormationReceiptAuthority=authority;
        var ids = new HashSet<ulong>();
        var usernames = new HashSet<string>(StringComparer.Ordinal);
        var secondaryZone = data.FormationReceiptAudit?.CrossHomeZone;
        foreach (var account in data.Accounts)
        {
            account.FoeInvasions?.Validate();
            if (account.FoeInvasions is not null && account.World is null)
                throw new InvalidDataException("Foe eligibility requires an existing role.");
            if (account.ObservedWorldInteractionAtMs is { } observed &&
                (account.World is null || observed == 0 || observed > long.MaxValue))
                throw new InvalidDataException("Observed authenticated world interaction requires an actual role and a positive timestamp; unknown history must remain absent.");
            if (account.AccountId == 0 || account.AccountId >= data.NextAccountId ||
                !ids.Add(account.AccountId) || string.IsNullOrWhiteSpace(account.Username) || !usernames.Add(account.Username))
                throw new InvalidDataException($"Saved account {account.AccountId} has invalid identity data.");
            bool hasCredentials = account.PasswordSalt is { Length: 16 } && account.PasswordHash is { Length: 32 } &&
                account.ResumeCredential is { Length: 32 } && account.RegistrationId is { Length: 16 } &&
                IsHex(account.RegistrationRequestHash, 64);
            bool isRoleOnly = secondaryZone is { ZoneId: > 1 } &&
                CrossRoleKey.TryDecode(account.AccountId, out var roleZone, out _, out _) && roleZone == secondaryZone.ZoneId &&
                account.PasswordSalt is { Length: 0 } && account.PasswordHash is { Length: 0 } &&
                account.ResumeCredential is { Length: 0 } && account.RegistrationId is { Length: 0 } &&
                account.RegistrationRequestHash == string.Empty;
            if (!hasCredentials && !isRoleOnly)
                throw new InvalidDataException($"Saved account {account.AccountId} has invalid credential data.");
            if ((account.World is null) != (account.PartnerState is null) ||
                (account.World is null) != (account.CreationId is null) ||
                (account.World is null) != (account.CreationRequestHash is null))
                throw new InvalidDataException($"Saved account {account.AccountId} has an incomplete role transaction.");
            if (account.World is null && account.LevelGiftClaimedMask is not null)
                throw new InvalidDataException($"Saved account {account.AccountId} has level-gift state without a role.");
            if (account.World is null && account.SignInState is not null)
                throw new InvalidDataException($"Saved account {account.AccountId} has sign-in state without a role.");
            if (account.World is null && (account.EquipmentInvestments is not null || account.EquipmentPaidCursors is not null))
                throw new InvalidDataException($"Saved account {account.AccountId} has equipment investments without a role.");
            if (account.World is null && (account.NextSoulBoneInstanceId is not null || account.SoulBoneInvestments is not null || account.PrivateShops is not null))
                throw new InvalidDataException($"Saved account {account.AccountId} has soul-bone or private-shop state without a role.");
            PrivateShopService.ValidateShape(account.PrivateShops);
            if (account.World is null && (account.TrainingInvestments is not null || account.PromotionInvestments is not null))
                throw new InvalidDataException($"Saved account {account.AccountId} has partner investments without a role.");
            SignInService.ValidateProgress(account.SignInState);
            if (account.DailyTasks is not null)
            {
                if (account.World is null) throw new InvalidDataException($"Saved account {account.AccountId} has daily-task state without a role.");
                DailyTaskService.ValidateState(account.DailyTasks);
            }
            if (account.World is not null)
            {
                if (account.LevelGiftClaimedMask is > 511)
                    throw new InvalidDataException($"Saved account {account.AccountId} has an invalid nine-tier level-gift mask.");
                if (account.CreationId is not { Length: 16 } || !IsHex(account.CreationRequestHash!, 64))
                    throw new InvalidDataException($"Saved account {account.AccountId} has an invalid role creation record.");
                ValidateWorld(account, data.RecoveryRulesVersion == ResourceRecovery.Version);
            }
        }
        // Domain audits consume parsed role state; validate that input before
        // following any protected cultivation history or derived projection.
        var receiptAudit = new FormationReceiptPolicy.StartupAudit(data);
        if (requireAuthority) AdminNoticeService.ValidateState(data);
        else AdminNoticeService.ValidateShape(data);
        if (requireAuthority) LocalLoginAnnouncementService.ValidateState(data);
        else LocalLoginAnnouncementService.ValidateShape(data);
        OperatorMailService.ValidateState(data, requireAuthority);
        if(requireAuthority)FormationReceiptPolicy.RequireOpenAuthority(data);
        foreach (var account in data.Accounts.Where(account => account.World is not null))
        {
            var world = WorldService.ReadSavedWorldDomains(account.World!,
                [EnterWorldResponse.MailboxFieldNumber, EnterWorldResponse.HeroesFieldNumber]);
            OperatorMailService.ValidateMailboxSources(data, account.AccountId, world.Mailbox.Baseline.Mails);
            SoulSpiritService.ValidateState(data, account.AccountId, world);
            PartnerStarService.ValidateState(data, account.AccountId, world);
            // FormationReceiptPolicy already validated the legacy envelope. Fengshen history exists only in the signed investment domain.
            if (data.FormationReceiptAudit is not null)
                PartnerDevelopmentService.ValidateFengshenResetState(data, account.AccountId, world);
        }
        ResourceMigration.ValidateMetadata(data);
        SixBoxDependencyService.ValidateShape(data);
        MidasService.ValidateShape(data);
        ArenaService.ValidateShape(data);
        ArenaService.ValidateRulerShape(data);
        GuildService.ValidateState(data);
        GuildBossRewardService.ValidateState(data);
        GuildBossService.ValidateState(data);
        GuildWarService.ValidateState(data);
        GroupDupService.ValidateState(data);
        GroupDupWeekMailService.ValidateState(data);
        HorseRacingMigration.Validate(data);
        HorseRacingPhase2Migration.Validate(data);
        TianMaRacingStatePolicy.Validate(data);
        FunAnswerMigration.Validate(data);
        GroupDupTitleService.ValidateState(data);
        DragonLegendService.ValidateState(data);
        DragonLegendWeekMailService.ValidateState(data);
        WeekTargetService.ValidateState(data);
        GuildDungeonResetService.ValidateState(data);
        GuildDungeonService.ValidateState(data);
        GuildTimedShopService.ValidateState(data);
        GuildDungeonChapterRewardService.ValidateState(data);
        GuildDungeonTreasureService.ValidateState(data);
        GuildService.ValidateEconomyState(data);
        GuildResearchService.ValidateState(data);
        ChatService.ValidateState(data);
        UserBarrageService.ValidateState(data);
        ArenaService.ValidateGodKingState(data);
        AncientRuinsService.ValidateShape(data);
        DragonTreasureService.ValidateShape(data);
        BeastService.ValidateShape(data);
        WorldBossService.ValidateShape(data);
        WorldBossGuildService.Validate(data);
        ForbiddenService.ValidateShape(data);
        ForbiddenDailyMigration.Validate(data);
        SignInAdvancedMigration.ValidateState(data);
        PremiumRouletteMigration.ValidateState(data);
        WeekendRouletteMigration.ValidateState(data);
        WeekendDiamondRouletteMigration.ValidateState(data);
        LevelGiftExchangeMigration.ValidateState(data);
        LevelGiftDiamondMigration.ValidateState(data);
        SevenDayRebateService.ValidateCoverage(data);
        FriendEnergyMigration.Validate(data);
        SoulBoneRobService.ValidateShape(data);
        SeaTrialService.ValidateShape(data);
        DailyDungeonMigration.Validate(data);
        PeakRoadMigration.Validate(data);
        BeastMigration.ValidateMetadata(data);
        var checkedDressTransitions = new Dictionary<string, DressService.CheckedHistoryStep>(StringComparer.Ordinal);
        foreach (var (key, operation) in data.Operations)
        {
            var parts = key.Split('/');
            if (parts.Length != 3 || !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) ||
                !ids.Contains(owner) || !(ushort.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var command) && command != 0 ||
                    parts[1].StartsWith("admin.", StringComparison.Ordinal) && parts[1].Length > 6 || CrossFoundationService.IsMirrorNamespace(parts[1]) || parts[1] == ForbiddenService.PatrolSystemNamespace || parts[1] == ForbiddenService.SweepStepNamespace || parts[1] == MineService.WeeklyNamespace || parts[1] == ArenaService.RulerEventNamespace || parts[1] == ArenaService.GodKingEventNamespace || parts[1] == ArenaService.PeakRoadEventNamespace || parts[1] == ZeroPurchaseService.EventNamespace || parts[1] == SourceMineService.EventNamespace || parts[1] == FieldFightService.EventNamespace || parts[1] == CrossFieldFightService.CrossEventNamespace || parts[1] == TemporaryVipService.EventNamespace || parts[1] == TianMaRacingRules.SettleEventNamespace) ||
                !IsHex(parts[2], 32) || operation is null || !IsHex(operation.RequestSha256, 64) ||
                operation.Response is not { Length: > 0 } || operation.CommittedAtMs < 0)
                throw new InvalidDataException("Saved operation ledger contains an invalid owner, operation ID or receipt header.");
            if ((operation.FoeBattle is not null) != (operation.ReceiptFormat == DungeonService.FoeReceiptFormat) ||
                operation.FoeBattle is not null && command!=259)
                throw new InvalidDataException("Foe battle receipt lost its exact format, command or source fact.");
            if (command == SocialMailService.Command || SocialMailService.IsReceipt(operation))
            {
                SocialMailService.ValidateOperation(data, owner, key, operation);
                continue;
            }
            if (operation.P3cHomeCrossReceipt is not null || parts[1] is "cross.peakarena" or "cross.hegemony")
            {
                P3cMultiZoneHost.ValidateHomeCrossOperation(data, key, operation, command);
                continue;
            }
            if (PeakArenaService.IsHomeReceipt(operation) || CrossServerHegemonyService.IsHomeReceipt(operation) || command is 213 or 214 or 232)
            {
                P3cMultiZoneHost.ValidateTournamentAction(data, key, operation, command);
                continue;
            }
            CrossFoundationService.ValidateCrossMirrorOperation(operation, key, command);
            if (CrossFoundationService.IsMirrorReceipt(operation))
            {
                if (operation.SeaTrialTeamSettlement is not null)
                    SeaTrialTeamService.ValidateHomeOperation(operation, key, command);
                continue;
            }
            if ((parts[1] == TemporaryVipService.EventNamespace) != (operation.ReceiptFormat == TemporaryVipService.EventFormat))
                throw new InvalidDataException("Temporary-VIP namespace and protected system format disagree.");
            if (TemporaryVipService.IsReceipt(operation))
            {
                TemporaryVipService.ValidateOperation(operation, key, command);
                continue;
            }
            if ((parts[1] == TianMaRacingRules.SettleEventNamespace) != (operation.ReceiptFormat == TianMaRacingRules.SettleEventVersion))
                throw new InvalidDataException("TianMa racing settlement namespace and exact settlement format disagree.");
            if (TianMaRacingService.IsReceipt(operation))
            {
                TianMaRacingService.ValidateOperation(operation, key, owner, command);
                continue;
            }
            if ((parts[1] == FieldFightService.EventNamespace) != (operation.ReceiptFormat == FieldFightService.EventFormat))
                throw new InvalidDataException("Field-fight namespace and exact terminal format disagree.");
            if (FieldFightService.IsReceipt(operation))
            {
                FieldFightService.ValidateOperation(operation, key, command);
                continue;
            }
            if ((parts[1] == CrossFieldFightService.CrossEventNamespace) != (operation.ReceiptFormat == CrossFieldFightService.CrossEventFormat))
                throw new InvalidDataException("Cross field-fight namespace and exact terminal format disagree.");
            if (CrossFieldFightService.IsHomeReceipt(operation))
            {
                CrossFieldFightService.ValidateHomeOperation(operation, key, command);
                continue;
            }
            if (WonderlandCheckpointService.IsReceipt(operation))
            {
                WonderlandCheckpointService.ValidateOperation(operation, key, command);
                continue;
            }
            if (command == 155 || SevenDayRebateService.IsReceipt(operation))
            {
                SevenDayRebateService.ValidateOperation(operation, key, command);
                continue;
            }
            SourceMineService.ValidateOperation(operation, key, command);
            ClaimCenterService.ValidateOperation(operation, key, command);
            if (command == 257 && !ClaimCenterService.IsReceipt(operation))
                throw new InvalidDataException("Claim-center257 requires its exact protected source receipt.");
            ZeroPurchaseService.ValidateOperation(operation, key, command);
            OpeningFundService.ValidateOperation(operation, key, command);
            if ((parts[1] == ArenaService.PeakRoadEventNamespace) != ArenaService.IsPeakRoadEvent(operation))
                throw new InvalidDataException("PeakRoad system namespace and protected event format disagree.");
            if (ArenaService.IsPeakRoadReceipt(operation)) { ArenaService.ValidatePeakRoadOperation(key, operation, command); continue; }
            if ((command == 221) != (GroupDupService.IsReceipt(operation) || CrossGroupDupService.IsLeaderReceipt(operation)))
                throw new InvalidDataException("GroupDup operation and protected command 221 disagree.");
            if ((command == 203) != DragonLegendService.IsReceipt(operation))
                throw new InvalidDataException("Dragon Legend operation and protected command 203 disagree.");
            if (command is 203 or 221) continue;
            if ((parts[1] == ForbiddenService.PatrolSystemNamespace) != (operation.ForbiddenPatrolEvent is not null) ||
                operation.ForbiddenPatrolEvent is { } patrolEvent && key != ForbiddenService.PatrolEventOperationKey(patrolEvent.Identity))
                throw new InvalidDataException("Patrol system event namespace or deterministic account/job/event/source identity is invalid.");
            if ((parts[1] == ForbiddenService.SweepStepNamespace) != (operation.ForbiddenSweepStep is not null) ||
                operation.ForbiddenSweepStep is { } sweepStep && key != ForbiddenService.SweepStepKey(owner, sweepStep))
                throw new InvalidDataException("Request-driven forbidden sweep step has another exact parent/run/source/step namespace or key.");
            if ((parts[1] == MineService.WeeklyNamespace) != (operation.MineWeeklyReceipt is not null)) throw new InvalidDataException("Mine weekly namespace and receipt disagree.");
            if(operation.MineWeeklyReceipt is not null) { MineService.ValidateWeeklyReceipt(key,operation);continue; }
            if ((parts[1] == ArenaService.RulerEventNamespace) != (operation.ReceiptFormat == ArenaService.RulerEventFormat)) throw new InvalidDataException("Ruler system namespace and protected event format disagree.");
            if (ArenaService.IsRulerReceipt(operation)) { ArenaService.ValidateRulerOperation(key,operation); continue; }
            if (command == 64) throw new InvalidDataException("Ruler battle has no complete protected source receipt.");
            if ((parts[1] == ArenaService.GodKingEventNamespace) != (operation.ReceiptFormat == ArenaService.GodKingEventFormat)) throw new InvalidDataException("God-king system namespace and protected event format disagree.");
            if (operation.GodKingReceipt is not null || operation.ReceiptFormat is ArenaService.GodKingReceiptFormat or ArenaService.GodKingEventFormat)
            { ArenaService.ValidateGodKingOperation(key, operation); continue; }
            if (command is 208 or 209 or 210) throw new InvalidDataException("God-king mutation has no complete protected source receipt.");
            GuildBossRewardService.ValidateOperationSource(operation,command);
            if(GuildBossRewardService.IsReceipt(operation))
            { GuildBossRewardService.ValidateCommitted(data,key,operation);continue; }
            GuildWarService.ValidateOperationSource(operation,command);
            if(GuildWarService.IsReceipt(operation))
            { GuildWarService.ValidateCommitted(data,key,operation);continue; }
            GuildBossService.ValidateOperationSource(operation,command);
            if(GuildBossService.IsReceipt(operation))
            { GuildBossService.ValidateCommitted(data,key,operation);continue; }
            GuildDungeonResetService.ValidateOperationSource(operation,command);
            if(GuildDungeonResetService.IsReceipt(operation))
            { GuildDungeonResetService.ValidateCommitted(data,key,operation);continue; }
            GuildDungeonTreasureService.ValidateOperationSource(operation,command);
            if(GuildDungeonTreasureService.IsReceipt(operation))
            { GuildDungeonTreasureService.ValidateCommitted(data,key,operation);continue; }
            GuildDungeonChapterRewardService.ValidateOperationSource(operation,command);
            if(GuildDungeonChapterRewardService.IsReceipt(operation))
            { GuildDungeonChapterRewardService.ValidateCommitted(data,key,operation);continue; }
            GuildTimedShopService.ValidateOperationSource(operation,command);
            if(GuildTimedShopService.IsReceipt(operation))
            { GuildTimedShopService.ValidateCommitted(data,key,operation);continue; }
            if (GuildDungeonService.IsReceipt(operation))
            { GuildDungeonService.ValidateCommitted(data,key,operation); continue; }
            if(command==235) throw new InvalidDataException("Guild dungeon235 has no complete protected source receipt.");
            GuildService.ValidateOperationSource(operation, command);
            GuildService.ValidateEconomyOperationSource(operation, command);
            GuildResearchService.ValidateOperationSource(operation, command);
            if (GuildResearchService.IsReceipt(operation))
            { GuildResearchService.ValidateCommitted(data, key, operation); continue; }
            if (GuildService.IsEconomyReceipt(operation))
            { GuildService.ValidateEconomyCommitted(data, key, operation); continue; }
            if (GuildService.IsReceipt(operation))
            { GuildService.ValidateCommitted(data, key, operation); continue; }
            ChatService.ValidateOperationSource(operation, command);
            UserBarrageService.ValidateOperationSource(operation, command);
            if (SeaTrialService.IsReceipt(operation))
            {
                SeaTrialService.ValidateOperationSource(operation,key,command);
                continue;
            }
            if (SeaTrialTeamService.IsLeaderReceipt(operation) || operation.SeaTrialTeamSettlement is not null)
            {
                SeaTrialTeamService.ValidateHomeOperation(operation, key, command);
                continue;
            }
            if (DailyDungeonService.IsReceipt(operation))
            {
                DailyDungeonService.ValidateOperationSource(key, operation, command);
                continue;
            }
            ResourceMigration.ValidateOperationResources(operation);
            ArenaService.ValidateOperationSource(operation, command);
            AncientRuinsService.ValidateOperationSource(operation);
            if ((command == 271) != (operation.AncientRuinsReceipt is not null))
                throw new InvalidDataException("Ancient-ruins canonical receipt must belong only to command271.");
            DragonTreasureService.ValidateOperationSource(operation);
            if ((command == 195) != (operation.DragonTreasureReceipt is not null))
                throw new InvalidDataException("Dragon-treasure canonical receipt must belong only to command195.");
            DragonTreasureService.ValidateRankOperationSource(operation);
            if ((command == 197) != (operation.DragonTreasureRankReceipt is not null))
                throw new InvalidDataException("Dragon-treasure canonical rank claim receipt must belong only to command197.");
            ForbiddenService.ValidateOperationSource(operation, command);
            MidasCatalog.ValidateOperation(operation,command);
            HiddenWeaponService.ValidateOperationSource(operation,command);
            InventoryService.ValidateOperationSource(operation,command,key);
            if (command == (ushort)DLHH.Protocol.Boot.V1.CommandId.AdvanceRandomItemBox &&
                ((operation.InventoryRuleVersion is not (RandomBoxCatalog.Version or SoulBoneFragmentBoxCatalog.Version or
                    HistoricalInventoryBoxCatalog.AwakeningVersion or HistoricalInventoryBoxCatalog.SupplyVersion or HistoricalRewardBoxCatalog.CurrencyVersion or
                    HistoricalRewardBoxCatalog.PartnerVersion) && !RemainingInventoryCatalog.IsVersion(operation.InventoryRuleVersion)) || operation.RandomBoxDraw is null))
                throw new InvalidDataException("A native random-box receipt is missing its published source and sampling evidence.");
            if (operation.InventoryRuleVersion == SoulBoneFragmentBoxCatalog.Version && command is not (55 or 56))
                throw new InvalidDataException("Soul-bone fragment-box provenance is attached to another command.");
            if (operation.RandomBoxDraw is not null && command != (ushort)DLHH.Protocol.Boot.V1.CommandId.AdvanceRandomItemBox)
                throw new InvalidDataException("Random-box sampling evidence is attached to a different command.");
            DungeonCatalog.ValidateMapBoxOperationSource(operation);
            EliteDungeonCatalog.ValidateOperationSource(operation, command);
            MemoryDungeonCatalog.ValidateOperationSource(operation, command);
            BanxiaShopCatalog.ValidateOperationSource(operation.ShopRuleVersion, operation.ShopSourceSha256);
            NormalShopCatalog.ValidateOperationSource(operation.NormalShopRuleVersion, operation.NormalShopSourceSha256);
            TemporaryVipSupplyCatalog.ValidateOperation(operation, key, command);
            PermanentDressSupplyCatalog.ValidateOperation(operation, key, command);
            TimedDressSupplyCatalog.ValidateOperation(operation, key, command);
            LuckyDrawSupplyCatalog.ValidateOperation(operation, key, command);
            FestivalSendSupplyCatalog.ValidateOperation(operation, key, command);
            FestivalPlayerSendService.ValidateSendOperation(operation, key, command);
            FestivalPlayerSendService.ValidateCandyOperation(operation, key, command);
            NormalDropCatalog.ValidateOperationSource(operation);
            LevelGiftCatalog.ValidateOperationSource(operation);
            RecruitCatalog.ValidateOperationSource(operation.RecruitRuleVersion, operation.RecruitSourceSha256);
            SignInCatalog.ValidateOperationSource(operation);
            SignInAdvancedMigration.ValidateOperation(operation, key, command);
            PremiumRouletteService.ValidateOperation(operation, key, command);
            LuckyCarnivalService.ValidateOperation(operation, key, command);
            PremiumRouletteService.ValidateWeekendOperation(operation, key, command);
            PremiumRouletteService.ValidateWeekendDiamondOperation(operation, key, command);
            LevelGiftService.ValidateExchangeOperation(operation, key, command);
            LevelGiftService.ValidateDiamondOperation(operation, key, command);
            SausageFeastService.ValidateOperation(operation, key, command);
            FestivalActivityService.ValidateOperation(operation, key, command);
            FestivalActivityService.ValidateDungeonDropOperation(operation, key, command);
            NightMarketService.ValidateOperation(operation, key, command);
            NightMarketBuffService.ValidateOperation(operation, key, command);
            MonthCardService.ValidateOperation(operation, key, command);
            VoucherCampaignService.ValidateOperation(operation, key, command);
            VoucherRedemptionService.ValidateOperation(operation, key, command);
            VoucherCommerceService.ValidateOperation(operation, key, command);
            PrivilegeInvestmentService.ValidateOperation(operation, key, command);
            NightMarketVoucherService.ValidateOperation(operation, key, command);
            HorseRacingService.ValidateOperation(operation, key, owner, command);
            HorseRacingService.ValidateExtraOperation(operation, key, owner, command);
            FunAnswerService.ValidateOperation(operation, key, owner, command);
            WeekTargetService.ValidateOperationSource(operation, key, command);
            MailService.ValidateOperationSource(operation);
            TaskCatalog.ValidateOperationSource(operation, command);
            EquipmentService.ValidateOperationSource(operation);
            SoulBoneService.ValidateOperationSource(operation);
            SoulBoneRobService.ValidateOperationSource(operation);
            DivinityService.ValidateOperationSource(operation, command);
            DungeonService.ValidateCoreOperation(operation,command);
            TitleEffects.ValidateEconomicOperation(key,operation,command);
            GuildResearchEffects.ValidateEconomicOperation(key,operation,command);
            SoulToolService.ValidateOperationSource(operation,command);
            DivineWingService.ValidateOperationSource(operation,command);
            SoulWeaponService.ValidateOperationSource(operation,command);
            if (command == 148 && operation.ReceiptFormat is not (DressService.Version or DressService.TimedUseFormat or DressService.TimedEventFormat))
                DressService.ValidateOperationSource(operation,command);
            PrivateShopService.ValidateOperationSource(operation);
            BeastService.ValidateOperationSource(operation);
            BeastDiscoveryEvidence.Validate(operation, command);
            DungeonService.ValidatePrivilegeSweepOperation(operation, command, key);
            if (operation.InventoryRuleVersion == BeastCatalog.Version && command != 53)
                throw new InvalidDataException("Beast-token inventory provenance is attached to another command.");
            if (command == 53 && DLHH.Protocol.ItemUse.V1.ItemUseMutation.Parser.ParseFrom(operation.Response).Rewards.Any(row => row.RewardType == 9) &&
                operation.InventoryRuleVersion != BeastCatalog.Version)
                throw new InvalidDataException("A beast-token use receipt lost its source policy.");
            if (command == 259 && operation.ReceiptFormat!=DressService.StrengthenAllFormat && operation.ReceiptFormat!=HeroAwakeningService.ResetVersion && operation.ReceiptFormat!=SoulWeaponService.CastUpgradeVersion && operation.ReceiptFormat!=SoulWeaponService.SyncMirrorVersion && operation.ReceiptFormat!=SoulSpiritService.BatchFormat && operation.ReceiptFormat!=DungeonService.FoeReceiptFormat && operation.ReceiptFormat!=ZeroPurchaseService.Version && operation.ReceiptFormat!=WorldBossService.ReceiptFormat && operation.ReceiptFormat!=DivineWingService.Version && operation.BeastRuleVersion != BeastCatalog.Version && operation.DependencyRuleVersion!=SixBoxDependencyCatalog.Version && operation.ReceiptFormat!=SourceSalesService.Version&&operation.ReceiptFormat!=TitleAcquisitionService.ReceiptFormat&&operation.ReceiptFormat!=PartnerStarService.Version&&operation.ReceiptFormat!=PartnerStarRetirement.Version&&operation.ReceiptFormat!=FunAnswerRules.Version&&operation.ReceiptFormat!=LuckyDrawCatalog.Version&&operation.ReceiptFormat!=MedalShopService.ReceiptFormat)
                throw new InvalidDataException("A beast mutation lacks its published source and policy receipt.");
            if(operation.DependencyRuleVersion is not null && command is not(158 or 259) || operation.DependencySourceSha256 is not null && operation.DependencyRuleVersion!=SixBoxDependencyCatalog.Version)
                throw new InvalidDataException("Dependency provenance is attached to another command or lacks its exact version.");
            if (operation.BeastRuleVersion is not null && command != 259)
                throw new InvalidDataException("Beast action provenance is attached to another command.");
            if (command is >= 41 and <= 46 or 52 && operation.SoulBoneRuleVersion != SoulBoneCatalog.Version)
                throw new InvalidDataException("A committed soul-bone operation lacks its source and policy receipt.");
            if (command is >= 48 and <= 50 && operation.SoulBoneRobRuleVersion != SoulBoneRobCatalog.Version)
                throw new InvalidDataException("A committed soul-bone robbery operation lacks its source and policy receipt.");
            if (operation.SoulBoneRobRuleVersion is not null && command is not (>= 48 and <= 50))
                throw new InvalidDataException("Soul-bone robbery provenance is attached to another command.");
            if (operation.SoulBoneRuleVersion is not null && command is not (>= 41 and <= 46 or 52))
                throw new InvalidDataException("Soul-bone source provenance is attached to another command.");
            if (command is 199 or 200 && (operation.PrivateShopRuleVersion is null || operation.PrivateShopAudit is null))
                throw new InvalidDataException("A private-shop mutation lacks its published source and policy receipt.");
            if ((operation.PrivateShopRuleVersion is not null || operation.PrivateShopAudit is not null) && command is not (199 or 200))
                throw new InvalidDataException("Private-shop provenance is attached to another command.");
            if (command is 199 or 200)
                PrivateShopService.ValidateCommitted(operation, ByteString.CopyFrom(Convert.FromHexString(parts[2])), command);
            if (operation.EquipmentRuleVersion == EquipmentCatalog.RecoveryVersion && command is not (37 or 119))
                throw new InvalidDataException("Equipment recovery provenance is attached to a different command.");
            if (operation.EquipmentRuleVersion == EquipmentRefinementSource.Version && command != 120)
                throw new InvalidDataException("Extended refinement-material provenance is attached to a different command.");
            if(operation.EquipmentRuleVersion==EquipmentCatalog.LateVersion && command is not (37 or 39 or 119))
                throw new InvalidDataException("Late-equipment provenance is attached to a different command.");
            if (operation.ReceiptFormat is not null)
            {
                var operationId = ByteString.CopyFrom(Convert.FromHexString(parts[2]));
                switch (operation.ReceiptFormat)
                {
                    case SignInAdvancedMigration.QualifierFormat when command == 237:
                    case SignInAdvancedMigration.ClaimFormat when command == 179:
                    case PremiumRouletteService.Version when command == 179:
                    case LuckyCarnivalService.Version when command == 179:
                    case PremiumRouletteService.WeekendVersion when command == 179:
                    case PremiumRouletteService.WeekendDiamondVersion when command == 179:
                    case LevelGiftService.ExchangeReceiptFormat when command == 179:
                    case LevelGiftService.DiamondReceiptFormat when command == 179:
                    case SausageFeastService.Version when command == 179:
                    case FestivalActivityCatalog.Version when command == 158:
                    case NightMarketService.Version when command == 179:
                    case NightMarketBuffService.Version when command == 179:
                    case MonthCardService.Version when command is 53 or 152:
                    case MonthCardService.PurchaseVersion when command == MonthCardService.PurchaseCommand:
                    case VoucherCampaignService.Format when command == 179:
                    case VoucherCommerceService.Version when command == VoucherCommerceService.Command:
                    case VoucherRedemptionService.Version or VoucherRedemptionService.GiftVersion when command == VoucherRedemptionService.Command:
                    case PrivilegeInvestmentService.Version when command == 179:
                    case NightMarketVoucherService.Version when command == 179:
                    case OpeningFundService.Version when command is 245 or 246 or 247:
                    case SourceMineService.Version when command == 179:
                    case SourceMineService.EventFormat when command == 0:
                    case ClaimCenterService.FieldFightVersion when command == 257:
                    case ClaimCenterService.VoucherClaimVersion when command == 257:
                    case ClaimCenterService.Version when command == 257:
                    case ZeroPurchaseService.Version when command == 259:
                    case ZeroPurchaseService.EventFormat when command == 0:
                    case ZeroPurchaseService.ClaimFormat when command is 123 or 157:
                        break;
                    case TimedDressSupplyCatalog.Version when command == 68:
                    case PermanentDressSupplyCatalog.Version when command == 68:
                    case TemporaryVipSupplyCatalog.Version when command == 68:
                    case LuckyDrawSupplyCatalog.Version when command == 68:
                    case LuckyDrawCatalog.Version when command == 259:
                    case LuckyDrawService.BoxUseReceiptFormat when command == 53:
                    case FestivalSendSupplyCatalog.Version when command == 68:
                    case FestivalPlayerSendService.Version when command == 53:
                    case FestivalPlayerSendService.CandyUseReceiptFormat when command == 53:
                        break;
                    case UserBarrageService.Version when command == 135:
                        UserBarrageService.ValidateCommitted(data, key, operation);
                        break;
                    case ChatService.Version when command == 133:
                    case ChatService.GuildVersion when command == 133:
                    case ChatService.TeamVersion when command == 133:
                        ChatService.ValidateCommitted(data, key, operation);
                        break;
                    case DivineWingService.Version when command is (>=86 and <=96 and not 94) or DivineWingService.FeatureActionCommand or DivineWingService.ConvertGemCommand:
                        DivineWingService.ValidateCommitted(data,operation,operationId,owner,command);
                        break;
                    case SoulWeaponService.Version when command is >=97 and <=108 and not 107 or 188:
                    case SoulWeaponService.CastUpgradeVersion when command == 259:
                    case SoulWeaponService.SyncMirrorVersion when command == 259:
                        SoulWeaponService.ValidateCommitted(data,operation,operationId,owner,command);
                        break;
                    case DressService.TimedEventFormat when command == 148:
                    case DressService.TimedUseFormat when command == 148:
                    case DressService.Version when command == 148:
                    case DressService.StrengthenAllFormat when command == 259:
                        checkedDressTransitions.Add(key, DressService.CheckHistoryStep(data, operation, operationId, owner, command));
                        break;
                    case DungeonService.FoeReceiptFormat when command==259:
                        DungeonService.ValidateFoeBattle(operation,key);
                        break;
                    case WorldBossService.ReceiptFormat when command==259:
                        WorldBossService.ValidateOperation(key,operation);
                        break;
                    case PartnerStarRetirement.Version when command==259:
                        PartnerStarRetirement.Validate(key, operation);
                        break;
                    case PartnerStarService.Version when command==259:
                        PartnerStarService.ValidateOperation(key,operation);
                        break;
                    case AncientRuinsService.ReceiptFormat when command==271:
                        AncientRuinsService.ValidateCommitted(operation,operationId,command);
                        break;
                    case DragonTreasureCatalog.Version when command == 195:
                        DragonTreasureService.ValidateCommitted(operation, operationId, command);
                        break;
                    case DragonTreasureWireSchema.RankVersion when command == 197:
                        DragonTreasureService.ValidateRankCommitted(operation, operationId, command);
                        break;
                    case MineService.ReceiptFormat when command==142:
                        MineService.ValidateReceipt(key,operation);
                        break;
                    case TitleAcquisitionService.ReceiptFormat when command==259:
                        TitleAcquisitionService.ValidateReceipt(key,operation);
                        break;
                    case MedalShopService.ReceiptFormat when command == 259:
                        MedalShopService.ValidateCommitted(operation, operationId, command);
                        break;
                    case ShrekAcademyService.ReceiptFormat when command == 226:
                        ShrekAcademyService.ValidateCommitted(operation, operationId, command);
                        break;
                    case TitleService.BadgeReceiptFormat when command==266:
                        TitleService.ValidateBadgeReceipt(key,operation);
                        break;
                    case TitleService.ReceiptFormat when command==72:
                    case TitleService.LegacyReceiptFormat when command==72:
                        TitleService.ValidateReceipt(key,operation);
                        break;
                    case RecruitU06Catalog.Version when command is 70 or 250 or 251:
                        RecruitU06Service.ValidateCommitted(operation,key);
                        break;
                    case DungeonService.PrivilegeSweepFormat when command == (ushort)DLHH.Protocol.Boot.V1.CommandId.AdvanceDungeonSweep:
                        DungeonService.ValidatePrivilegeSweepOperation(operation, command, key);
                        break;
                    case HiddenWeaponSourceCatalog.Version when command is 74 or 75 or 76 or 77 or 80 or 81:
                    case HiddenWeaponService.HeartContextReceiptFormat when command is 74 or 75 or 76 or 77 or 80 or 81:
                    case HiddenWeaponService.CoreContextReceiptFormat when command is 74 or 75 or 76 or 77 or 80 or 81:
                        HiddenWeaponService.ValidateCommitted(data,operation, operationId, command, owner, data.TicketSigningKey, receiptAudit);
                        break;
                    case EquipmentService.PaidHistoryFormat when command is 37 or 39 or 119 or 120:
                        EquipmentService.ValidatePaidOperation(data,key,operation,EquipmentCatalog.HistorySource.Value);
                        break;
                    case HeartMethodCatalog.Version when command is 223 or 224:
                    case HeartMethodService.CoreContextReceiptFormat when command is 223 or 224:
                        HeartMethodService.ValidateCommitted(operation, owner, command, operationId);
                        break;
                    case ArenaCatalog.Version when command is 61 or 62 or 71:
                    case ArenaService.CoreContextReceiptFormat when command is 61 or 62 or 71:
                        // Complete source replay is performed by ArenaService before hosting or replaying gameplay.
                        break;
                    case DivinitySourceCatalog.Version when command == 15:
                    case DivinityService.CoreContextReceiptFormat when command == 15:
                        DivinityService.ValidateCommitted(operation, operationId, ulong.Parse(parts[0], CultureInfo.InvariantCulture));
                        break;
                    case RemainingInventoryCatalog.ReceiptFormat when command is 54 or 55 or 56:
                        RemainingInventoryCatalog.Validate(operation,command,key);
                        break;
                    case PartnerDevelopmentService.RuleVersion when command is 73 or 228:
                    case PartnerDevelopmentService.MaterialRuleVersion when command is 73 or 228:
                    case PartnerDevelopmentService.RefundRuleVersion when command == 228:
                        PartnerDevelopmentService.ValidateReceipt(operation, operationId, command);
                        break;
                    case PartnerDevelopmentService.FengshenResetFormat when command == 228:
                        PartnerDevelopmentService.ValidateFengshenResetCommitted(data,operation,operationId,ulong.Parse(parts[0],System.Globalization.CultureInfo.InvariantCulture));
                        break;
                    case SoulSpiritService.Format when command == 228:
                        SoulSpiritService.ValidateOperation(operation, operationId);
                        break;
                    case SoulSpiritService.BatchFormat when command == 259:
                        SoulSpiritService.ValidateBatchOperation(operation, operationId);
                        break;
                    case SourceSalesService.Version when command is 107 or 259:
                        SourceSalesService.ValidateCommitted(operation,operationId,command);
                        break;
                    case PartnerRecoveryService.Version when command == 185:
                        PartnerRecoveryService.ValidateCommitted(data,operation,operationId,owner);
                        break;
                    case TrainingService.Format when command == 228:
                        TrainingService.ValidateCommitted(operation, operationId);
                        break;
                    case PromotionService.Format when command == 228:
                        PromotionService.ValidateCommitted(operation, operationId);
                        break;
                    case SoulBoneCatalog.Version when command is >= 41 and <= 46 or 52:
                        SoulBoneService.ValidateCommitted(operation, operationId, command);
                        break;
                    case SoulBoneRobCatalog.Version when command is >= 48 and <= 50:
                    case SoulBoneRobService.CoreContextReceiptFormat when command==48:
                    case SoulBoneRobService.PvpReceiptFormat when command==48:
                        SoulBoneRobService.ValidateCommitted(operation, operationId, command);
                        break;
                    case SoulToolService.Version when command is 82 or 83 or 85:
                    case SoulToolService.HeartContextReceiptFormat when command is 82 or 83 or 85:
                    case SoulToolService.CoreContextReceiptFormat when command is 82 or 83 or 85:
                        SoulToolService.ValidateCommitted(data, operation, operationId, owner, command, receiptAudit);
                        break;
                    case BeastCatalog.Version when command == 259:
                    case BeastService.CoreContextReceiptFormat when command==259:
                        BeastService.ValidateCommitted(operation, operationId, command);
                        break;
                    case FriendEnergyMigration.Version when command is 125 or 126 or 127 or 129 or 130:
                        ForbiddenFriendService.ValidateEnergyOperation(operation,command);
                        break;
                    case ForbiddenFriendService.Version when command is 125 or 126 or 127:
                        ForbiddenFriendService.ValidateOperationSource(operation,command);
                        break;
                    case ForbiddenService.PatrolEventFormat when command == 0:
                    case ForbiddenService.SweepStepFormat when command == 0:
                    case ForbiddenService.SweepRequestFormat when command == 138:
                        ForbiddenService.ValidateOperationSource(operation,command);
                        break;
                    case ForbiddenCatalog.Version when command is 138 or 139:
                    case ForbiddenShopCatalog.Version when command == 68:
                        ForbiddenService.ValidateOperationSource(operation,command);
                        break;
                    case SixBoxDependencyCatalog.Version when command is 158 or 259:
                        SixBoxDependencyService.ValidateCommitted(operation,operationId,command);
                        break;
                    case HorseRacingRules.Version when command == 219:
                    case HorseRacingPhase2Migration.ItemsVersion when command == 219:
                    case HorseRacingPhase2Migration.ChatVersion when command == 219:
                    case FunAnswerRules.Version when command == 259:
                        break;
                    case HeroAwakeningService.ResetVersion when command == 259:
                        HeroAwakeningService.ValidateResetCommitted(data, operation, operationId, owner);
                        break;
                    case HeroMirrorService.Version when command == 190:
                        HeroMirrorService.ValidateCommitted(operation, operationId);
                        break;
                    case ShopService.VipGiftReceiptFormat when command == 69:
                        ShopService.ValidateVipGiftReceipt(operation);
                        break;
                    case SoulCoreService.ReceiptFormat when command is 68 or 201 or 223 or 224:
                    case SoulCoreService.BattleReceiptFormat when command==261:
                    case DungeonService.CoreContextReceiptFormat when command==33:
                        // The signed root above already verified the complete Core source sequence.
                        break;
                    default:
                        throw new InvalidDataException("Saved operation declares an unknown receipt format or incompatible command.");
                }
                continue;
            }
            if (parts[1] == "73")
                HeroDevelopmentService.ValidateBreakthroughReceipt(operation.Response, ByteString.CopyFrom(Convert.FromHexString(parts[2])));
            if (parts[1] == "35")
                HeroDestinyService.ValidateReceipt(operation.Response, ByteString.CopyFrom(Convert.FromHexString(parts[2])));
            if (parts[1] == "228")
                SoulDevelopmentService.ValidateReceipt(operation.Response, ByteString.CopyFrom(Convert.FromHexString(parts[2])));
            if (command is >= 111 and <= 115)
                HeroAwakeningService.ValidateReceipt(operation.Response, ByteString.CopyFrom(Convert.FromHexString(parts[2])), command);
        }
        DivinityService.ValidateState(data);
        HiddenWeaponService.ValidateHistory(data);
        SoulToolService.ValidateHistory(data, receiptAudit);
        DivineWingService.ValidateHistory(data);
        SoulWeaponService.ValidateHistory(data);
        DressService.ValidateHistory(data, checkedDressTransitions);
        TimedDressSupplyCatalog.ValidateHistory(data);
        LuckyDrawSupplyCatalog.ValidateHistory(data);
        FestivalSendSupplyCatalog.ValidateHistory(data);
        WorldBossService.ValidateHistory(data);
        EquipmentService.ValidatePaidHistory(data);
        HeartMethodService.ValidateState(data);
        return data;
    }

    private sealed class OwnedWriterLease(string fullPath)
        : FileStream(fullPath + ".writer-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal static void RequireWriterLease(string path, IDisposable lease)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (lease is not OwnedWriterLease held || !held.CanWrite || !string.Equals(held.Name, Path.GetFullPath(path) + ".writer-lock", comparison))
            throw new InvalidOperationException("Before-serve history optimization requires the active writer lease for this exact primary.");
    }

    public static IDisposable AcquireWriterLease(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        SaveWriterPath.RequireNamedFile(fullPath);
        // The stable adjacent file protects ownership across atomic save replacement.
        return new OwnedWriterLease(fullPath);
    }

    public WorldPublicationCapture ReadPublished(ulong accountId, Func<SaveData, WorldPublicationStamp, byte[]> serialize) =>
        ReadPublishedCore(accountId, (data, stamp, _) => new WorldPublicationCapture(stamp, serialize(data, stamp).ToArray()), detachRoot: true);

    // The fixed projector reads the immutable published snapshot; callers receive only detached wire and an opaque version.
    internal (object Version, OperateDressResponse? Response) ReadPublishedTimedDress(ulong accountId,
        OperateDressResponse? response = null, uint target = 0, object? checkedVersion = null) =>
        ReadPublishedCore<(object, OperateDressResponse?)>(accountId, (data, stamp, version) =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var at = _threadCapture?.TimedDressCaptureAt ?? throw new InvalidOperationException("Timed dress capture time requires its active publication.");
            var captureMs = checked((ulong)at.ToUnixTimeMilliseconds());
            if (captureMs == 0) throw new InvalidDataException("Dress publication requires a positive capture time.");
            // Preparation runs before the comparison, so an expiry publishes a new version.
            return (version, ReferenceEquals(version, checkedVersion) ? null : DressService.ProjectTimed(account, stamp, captureMs,
                response ?? new OperateDressResponse { Mutation = new() }, target));
        }, detachRoot: false);

    private T ReadPublishedCore<T>(ulong accountId, Func<SaveData, WorldPublicationStamp, object, T> project, bool detachRoot)
    {
        if (IsCurrentThreadInMutationOrCapture())
            throw new InvalidOperationException("A store mutation or publication capture cannot reenter another mutation/capture.");
        var (state, timedDressPreparedAt) = PrepareBusinessRead();
        var frozen = detachRoot ? CloneDetached(state.Data) : state.Data;
        var previousCapture = _threadCapture;
        _threadCapture = new ActiveCapture(this, frozen, timedDressPreparedAt, previousCapture);
        try
        {
            var stamp = WorldPublicationPolicy.ForAccount(frozen, accountId);
            return project(frozen, stamp, state.Version);
        }
        finally { _threadCapture = previousCapture; }
    }

    public WorldPublicationCapture CommitPublished<T>(ulong accountId, Func<SaveData, T> mutation, Func<SaveData, T, WorldPublicationStamp, byte[]> serialize) =>
        CommitCore(data =>
        {
            var stamp = WorldPublicationPolicy.ForAccount(data, accountId);
            var result = mutation(data);
            // Projection bytes stay private until the final full audit and durable write both succeed.
            return new WorldPublicationCapture(stamp, serialize(data, result, stamp).ToArray());
        });

    public byte[] ExportSnapshot()
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);
        return JsonSerializer.SerializeToUtf8Bytes(state.Data, Json);
    }

    internal byte[] ExportBackupSnapshot() => ExportPersistedSnapshot();

    internal byte[] ExportPersistedSnapshot()
    {
        lock (_gate)
        {
            var current = _published.Data;
            ValidateAuthorityOnDisk(current);
            RequireNoPendingCrossBatch(_path, current);
            if (_checkpoints is null) return File.ReadAllBytes(_path);
            return _checkpoints.Export();
        }
    }

    internal string HashPersistedSnapshot()
    {
        lock (_gate)
            return InspectPersistedSnapshotLocked().Sha256;
    }

    internal (string Sha256, long Length, bool Minified) InspectPersistedSnapshotLocked()
    {
        var current = _published.Data;
        ValidateAuthorityOnDisk(current);
        RequireNoPendingCrossBatch(_path, current);
        if (_checkpoints is not null) return _checkpoints.InspectExport();
        using var file = File.OpenRead(_path);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        byte secondByte = 0;
        int read;
        while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (total == 0 && read > 1) secondByte = buffer[1];
            else if (total == 1) secondByte = buffer[0];
            total += read;
            hasher.AppendData(buffer, 0, read);
        }
        return (Convert.ToHexString(hasher.GetHashAndReset()), total, total > 1 && secondByte == (byte)'"');
    }

    internal (long Length, string Sha256) ExportPersistedSnapshotToStream(Stream destination)
    {
        lock (_gate)
        {
            var current = _published.Data;
            ValidateAuthorityOnDisk(current);
            RequireNoPendingCrossBatch(_path, current);
            if (_checkpoints is not null) return _checkpoints.ExportToStream(destination);
            using var file = File.OpenRead(_path);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long total = 0;
            int read;
            while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                hasher.AppendData(buffer, 0, read);
                destination.Write(buffer, 0, read);
            }
            return (total, Convert.ToHexString(hasher.GetHashAndReset()));
        }
    }

    // Reusing a validated detached startup snapshot still checks its independently owned authority.
    internal void ValidateOwnedAuthority()
    {
        ValidateAuthorityOnDisk(Volatile.Read(ref _published).Data);
    }

    public SaveData ReadBusiness()
    {
        var (state, _) = PrepareBusinessRead();
        return CloneDetached(state.Data);
    }

    public SaveData Read()
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);
        return CloneDetached(state.Data);
    }

    internal (SaveData Snapshot, IReadOnlyList<string> EquipmentKeys) ReadBattleHistory(ulong owner)
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);
        return (CloneDetached(state.Data), ActivityReceiptReadIndex.PublishedEquipmentKeys(state.Data, owner));
    }

    // Cross-home inspection needs the post-settlement root and that exact root's owner keys.
    internal (SaveData Snapshot, IReadOnlyList<string> EquipmentKeys) ReadBusinessBattleHistory(ulong owner) =>
        ReadActivityProjection(published => (CloneDetached(published), ActivityReceiptReadIndex.PublishedEquipmentKeys(published, owner)));

    // Startup validators share a detached snapshot only until a committed root replaces it.
    internal SaveData ReadStartupSnapshot(ref (object? Version, SaveData? Detached) cache)
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);
        if (ReferenceEquals(cache.Version, state.Version) && cache.Detached is { } current)
            return current;
        var detached = CloneDetached(state.Data);
        cache = (state.Version, detached);
        return detached;
    }

    // Internal pure projections return detached data and never settle business state.
    internal T ReadUnsettledProjection<T>(Func<SaveData, T> project)
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);
        return project(state.Data);
    }

    internal T ReadUnsettledProjection<T>(Func<SaveData, object, T> project)
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);
        return project(state.Data, state.Version);
    }

    // Notice polling is strictly read-only, including when unrelated temporary VIP expiry is due.
    internal T ReadAdminNoticeProjection<T>(Func<SaveData, T> projection)
        => ReadUnsettledProjection(projection);

    // Activity polling returns detached projections without cloning unrelated battle history.
    internal T ReadActivityProjection<T>(Func<SaveData, T> projection)
    {
        var (state, _) = PrepareBusinessRead();
        return projection(state.Data);
    }

    internal T ReadActivityProjectionWithVersion<T>(Func<SaveData, object, T> projection)
    {
        var (state, _) = PrepareBusinessRead();
        return projection(state.Data, state.Version);
    }

    internal (uint Rank, uint HighestRank)? ReadArenaRanks(ulong accountId)
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);
        var arena = state.Data.Accounts.SingleOrDefault(row => row.AccountId == accountId)?.Arena;
        return arena is null ? null : (arena.Rank, arena.HighestRank);
    }

    // Pure internal scheduling predicates only: observe the current store under its
    // authority boundary and return a bool, never a mutable saved-state reference.
    internal bool ReadSettlementDecision(Func<SaveData, bool> isDue)
    {
        var state = Volatile.Read(ref _published);
        ValidateAuthorityOnDisk(state.Data);
        return isDue(state.Data);
    }

    public T Commit<T>(Func<SaveData, T> mutation) => CommitCore(mutation);

    // These battle entry points cannot change paid-equipment receipts before assembling their own formation.
    internal T CommitWithBattleEquipmentKeys<T>(ulong owner, Func<SaveData, IReadOnlyList<string>, T> mutation) =>
        CommitCore(draft => mutation(draft, ActivityReceiptReadIndex.PublishedEquipmentKeys(_published.Data, owner)));

    internal T CommitWithBattleEquipmentOwners<T>(Func<SaveData, Func<ulong, IReadOnlyList<string>>, T> mutation) =>
        CommitCore(draft =>
        {
            var published = _published.Data;
            return mutation(draft, owner => ActivityReceiptReadIndex.PublishedEquipmentKeys(published, owner));
        });

    // Only the forbidden shop's exact transaction can use these keys before it appends its own receipt.
    internal T CommitWithForbiddenShopKeys<T>(ulong owner, Func<SaveData, SaveData, IReadOnlyList<string>, T> mutation) =>
        CommitCore(draft =>
        {
            var published = _published.Data;
            return mutation(draft, published, ActivityReceiptReadIndex.PublishedForbiddenShopKeys(published, owner));
        });

    // World settlement does not append or change equipment-payment receipts.
    internal T CommitWorldRead<T>(ulong owner, Func<SaveData, IReadOnlyList<string>, T> mutation, bool prepareCheckpoint = false)
    {
        var timing = StoreCommitEvents.Log.IsEnabled() ? new WorldCommitTiming() : null;
        Action? prewrite = null;
        var result = CommitCore(draft => mutation(draft, ActivityReceiptReadIndex.PublishedEquipmentKeys(_published.Data, owner)),
            timing: timing, checkpointWork: prepareCheckpoint ? work => prewrite = work : null);
        if (prewrite is not null)
        {
            prewrite();
            if (timing is not null) timing.OutsideCheckpoint = timing.Split();
        }
        if (timing is not null) StoreCommitEvents.Log.Complete(timing);
        return result;
    }

    // Resolve exact idempotent receipts under the same lock as the first writer without advancing publication.
    internal T ResolveOrCommit<T>(Func<SaveData, T?> resolve, Func<SaveData, T> mutation) where T : class
    {
        lock (_gate)
        {
            if (IsCurrentThreadInMutationOrCapture()) throw new InvalidOperationException("A store mutation or publication capture cannot reenter another mutation/capture.");
            ValidateAuthorityOnDisk(_published.Data);
            SettleTemporaryVipLocked();
            _ = SettleTimedDressLocked();
            return resolve(_published.Data) ?? CommitCore(mutation);
        }
    }

    // An exact no-op may reuse the published work, but a due settlement must remain in the original atomic draft.
    internal T ResolveNoOpOrCommit<T>(Func<SaveData, T?> resolve, Func<SaveData, T> mutation,
        Func<SaveData, bool>? canTryNoOp = null) where T : class
    {
        lock (_gate)
        {
            if (IsCurrentThreadInMutationOrCapture())
                throw new InvalidOperationException("A store mutation or publication capture cannot reenter another mutation/capture.");
            var current = _published;
            ValidateAuthorityOnDisk(current.Data);
            RequireNoPendingCrossBatch(_path, current.Data);
            if (canTryNoOp?.Invoke(current.Data) == false || HasAutomaticSettlementWorkFor(current))
                return CommitCore(mutation);
            return resolve(current.Data) ?? CommitCore(mutation);
        }
    }

    internal WorldPublicationStamp ResolveUnchangedShopStamp(SaveData draft, WorldPublicationStamp draftStamp)
    {
        if (!Monitor.IsEntered(_gate) || !ReferenceEquals(draft, _activeDraft) || _activeShopPreludeChanged is not { } preludeChanged)
            throw new InvalidOperationException("A shop publication stamp requires the current prepared shop draft.");
        return preludeChanged ? draftStamp : WorldPublicationPolicy.ForAccount(_published.Data, draftStamp.AccountId);
    }

    // Only battle draft paths that cannot change paid equipment receipts may use the published selection.
    internal IReadOnlyList<string> ReadBattleEquipmentKeysInDraft(SaveData draft, ulong owner)
    {
        RequireActiveDraft(draft, "Battle equipment history selection");
        return ActivityReceiptReadIndex.PublishedEquipmentKeys(_published.Data, owner);
    }

    private void RequireActiveDraft(SaveData draft, string operation)
    {
        if (!Monitor.IsEntered(_gate) || _activeDraft is null || !ReferenceEquals(draft, _activeDraft))
            throw new InvalidOperationException(operation + " requires the exact active store draft.");
    }

    internal void RegisterFinalReceipt(SaveData draft, string key, OperationRecord record)
    {
        RequireActiveDraft(draft, "Final receipt registration");
        FormationReceiptPolicy.RegisterForStoreFinalAudit(draft, key, record);
    }

    internal void RegisterFinalFieldFightTransfer(SaveData draft, string key, OperationRecord action,
        Func<(string Key, OperationRecord Record)> createTerminal)
    {
        RequireActiveDraft(draft, "Final receipt registration");
        FormationReceiptPolicy.RegisterFieldFightTransferForStoreFinalAudit(draft, key, action, createTerminal);
    }

    internal void PrepareCrossMutation(Action<SaveData> mutation, Action<SaveData> keepDraft) =>
        CommitCore(data => { mutation(data); return true; }, keepDraft);

    internal void AdoptCrossSnapshot(SaveData data)
    {
        if (!Monitor.IsEntered(_gate))
            throw new InvalidOperationException("Cross batch must hold all home-zone locks while publishing.");
        PublishInMemorySnapshot(data);
    }

    private void PublishInMemorySnapshot(SaveData data)
    {
        var next = new PublishedState(data, new object());
        _data = data;
        Volatile.Write(ref _published, next);
    }

    internal void InvalidateCrossBatch() => Volatile.Write(ref _crossBatchInvalidated, true);

    private T CommitCore<T>(Func<SaveData, T> mutation, Action<SaveData>? keepCrossDraft = null, WorldCommitTiming? timing = null,
        Action<Action?>? checkpointWork = null, Func<bool>? unchangedShopRead = null,
        Func<SaveData, (DateTimeOffset? VipAt, DateTimeOffset? DressAt, T? Result)>? probeShopRead = null,
        Func<SaveData, bool>? holdForHiddenProof = null)
    {
        lock (_gate)
        {
            if (timing is not null) timing.Wait = timing.Split();
            if (IsCurrentThreadInMutationOrCapture()) throw new InvalidOperationException("A store mutation or publication capture cannot reenter another mutation/capture.");
            Volatile.Write(ref _activeMutationThreadId, Environment.CurrentManagedThreadId);
            try
            {
                var originState = _published;
                var origin = originState.Data;
                ValidateAuthorityOnDisk(origin);
                RequireNoPendingCrossBatch(_path, origin);
                if (timing is not null) timing.Guards = timing.Split();
                var shopRead = probeShopRead?.Invoke(origin);
                if (shopRead is { Result: { } unchanged }) return unchanged;
                var pending = _activeDraft = CloneDraft(origin);
                ActivityReceiptReadIndex.SeedDraft(origin, pending);
                if (timing is not null) timing.Clone = timing.Split();
                WorldPublicationPolicy.Advance(pending);
                var publication = pending.PublicationState;
                var preludeChanged = false;
                if (pending.TemporaryVipActivation is not null)
                {
                    _temporaryVipAcceptedAt = shopRead?.VipAt ?? TemporaryVipBusinessTime();
                    preludeChanged = TemporaryVipService.SettleDue(pending, _temporaryVipAcceptedAt.Value);
                }
                if (Volatile.Read(ref _timedDressClock) is not null)
                    _timedDressAcceptedAt = shopRead?.DressAt ?? _timedDressBoundaryAt ?? TimedDressBusinessTime(originState.HasTimedDress);
                if (originState.HasTimedDress)
                {
                    var timedAt = _timedDressAcceptedAt ?? throw new InvalidOperationException("Timed dress mutation requires explicit bound clock.");
                    // The VIP prelude changes profile and balances, not the committed dress ownership or deadline.
                    if (HasTimedDressExpiry(originState, timedAt))
                    {
                        _timedDressSettlement!(pending, timedAt);
                        preludeChanged = true;
                    }
                }
                if (unchangedShopRead is not null) _activeShopPreludeChanged = preludeChanged;
                if (timing is not null) timing.Prelude = timing.Split();
                var result = mutation(pending);
                if (timing is not null) timing.Business = timing.Split();
                if (pending.PublicationState != publication)
                    throw new InvalidDataException("Business mutation/capture cannot replace or roll back the store-owned publication clock.");
                if (pending.SchemaVersion != origin.SchemaVersion)
                    throw new InvalidDataException("Business mutation cannot change the store-owned save format.");
                // These shop-only observations made no world, shelf, recruit-state or receipt changes.
                if (!preludeChanged && unchangedShopRead?.Invoke() == true) return result;
                if (holdForHiddenProof?.Invoke(pending) != true)
                    FinishMutation(pending, keepCrossDraft, timing, checkpointWork);
                return result;
            }
            finally { _activeDraft = null; _activeShopPreludeChanged = null; _temporaryVipAcceptedAt = null; _timedDressAcceptedAt = null; Volatile.Write(ref _activeMutationThreadId, -1); }
        }
    }

    private void FinishMutation(SaveData pending, Action<SaveData>? keepCrossDraft = null,
        WorldCommitTiming? timing = null, Action<Action?>? checkpointWork = null)
    {
        var origin = _published.Data;
        HandbookDiscovery.Observe(origin, pending);
        LevelGiftExchangeMigration.ObserveProgress(origin, pending);
        SevenDayRebateService.ObserveProgress(origin, pending);
        ShrekAcademyService.ObserveProgress(origin, pending);
        if (timing is not null) timing.Observers = timing.Split();
        FormationReceiptPolicy.ValidateCommit(pending, origin);
        ForbiddenService.ValidatePrivilegeChanges(origin, pending);
        AdminNoticeService.ValidateState(pending);
        LocalLoginAnnouncementService.ValidateState(pending);
        if (timing is not null) timing.Audit = timing.Split();
        if (keepCrossDraft is not null)
        {
            keepCrossDraft(pending);
            return;
        }

        if (_checkpoints is null)
        {
            WriteSnapshot(_path, pending, create: false);
            if (timing is not null) timing.Publish = timing.Split();
        }
        else
        {
            var snapshot = RenderCheckpointSnapshot(pending, _checkpoints);
            if (timing is not null) timing.Serialize = timing.Split();
            _checkpoints.Publish(snapshot, timing);
        }
        PublishInMemorySnapshot(pending);
        checkpointWork?.Invoke(_checkpoints?.ReserveCompaction());
    }

    private void ValidateAuthorityOnDisk() => ValidateAuthorityOnDisk(Volatile.Read(ref _published).Data);

    private void ValidateAuthorityOnDisk(SaveData published)
    {
        if (Volatile.Read(ref _crossBatchInvalidated))
            throw new InvalidDataException("A committed cross-store batch needs recovery; close the host and reopen the full save set.");
        var actual=FormationReceiptPolicy.LoadAuthority(_path);var expected=published.FormationReceiptAuthority;
        if(expected is null)
        {
            if(actual is not null)throw new InvalidDataException("Formation authority appeared outside this open store; close and explicitly reopen the validated pair.");
            return;
        }
        if(actual is null || actual.Version!=expected.Version || actual.StoreIdentity!=expected.StoreIdentity || actual.RegistrySha256!=expected.RegistrySha256 ||
            !CryptographicOperations.FixedTimeEquals(actual.SigningKey,expected.SigningKey) || actual.PublicationActivationId != expected.PublicationActivationId || actual.TitleActivationSha256!=expected.TitleActivationSha256||actual.TitleAcquisitionActivationSha256!=expected.TitleAcquisitionActivationSha256 || actual.MineActivationSha256!=expected.MineActivationSha256)
            throw new InvalidDataException("The open store's independent formation authority was removed or changed.");
    }

    private SaveData CloneDraft(SaveData data)
    {
        var copy = SaveDataCloner.CloneDraft(data);
        RecordHashMemo.BindClone(data, copy, _checkpoints?.HistoryDictionary);
        return copy;
    }

    private SaveData CloneDetached(SaveData data)
    {
        var copy = SaveDataCloner.CloneDetached(data);
        RecordHashMemo.BindClone(data, copy, _checkpoints?.HistoryDictionary);
        return copy;
    }
    internal void CopyFormationAuthorityTo(string path)
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            if (_data.FormationReceiptAuthority is null) return;
            var bytes = File.ReadAllBytes(_path + FormationReceiptPolicy.AuthoritySuffix);
            var target = Path.GetFullPath(path) + FormationReceiptPolicy.AuthoritySuffix;
            var owned = false; var complete = false;
            try
            {
                using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None); owned = true;
                file.Write(bytes); file.Flush(flushToDisk: true); complete = true;
            }
            finally { if (owned && !complete) File.Delete(target); }
        }
    }
    internal static void WriteFormationMigration(string path,SaveData data)
    {
        if (SaveCheckpointStorage.HasPointer(path))
            throw new InvalidOperationException("This legacy-only migration requires a restored portable snapshot, not an active checkpoint root.");
        RequireNoPendingCrossBatch(path, data);
        WriteSnapshot(path, data, create:false);
    }

    private static void RequireNoPendingCrossBatch(string path, SaveData data)
    {
        if (data.FormationReceiptAudit?.CrossFoundation is not null)
        {
            if (File.Exists(CrossBatchJournal.IntentPath(CrossWorldStore.DefaultPathForPrimary(path))))
                throw new InvalidDataException("Recover the pending cross-save batch before changing a primary home.");
        }
        else if (data.FormationReceiptAudit?.CrossHomeZone is { } binding)
        {
            var homePath = Path.GetFullPath(path);
            for (var dir = Directory.GetParent(homePath); dir is not null; dir = dir.Parent)
            {
                var shared = Path.Combine(dir.FullName, CrossWorldStore.FileName);
                if (File.Exists(CrossBatchJournal.IntentPath(shared)) && CrossWorldStore.PendingBatchCanAffectHome(shared, homePath, binding))
                    throw new InvalidDataException("Recover the pending cross-save batch before changing a secondary home.");
            }
        }
    }

    private static bool IsHex(string value, int length) =>
        value is not null && value.Length == length && value.All(char.IsAsciiHexDigit);

    private static void ValidateWorld(AccountRecord account, bool recoveryEnabled)
    {
        EnterWorldResponse world;
        GetPartnerDevelopmentStateResponse partners;
        try
        {
            world = EnterWorldResponse.Parser.ParseFrom(account.World!);
            partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
        }
        catch (InvalidProtocolBufferException error)
        {
            throw new InvalidDataException($"Saved account {account.AccountId} contains invalid world or partner protobuf.", error);
        }
        if (world.Profile?.Baseline?.Role?.PlayerId != account.AccountId || world.Ready?.Cursor is null ||
            world.Profile.Baseline.Role.Level is < 1 or > 180 ||
            world.Inventory?.Baseline is null || world.Wallet?.Baseline is null || world.Formation?.Baseline is null ||
            world.Title?.Baseline is null || world.Divinity?.Baseline is null || world.Home?.Baseline is null ||
            world.Dress?.Baseline is null || world.Shop?.Baseline is null || world.Mailbox?.Baseline is null ||
            world.Social?.ChatAccess is null || world.Guild?.Snapshot?.Membership is null ||
            world.Guild.Snapshot.BaseRules is null || world.Mine?.Baseline is null ||
            world.ForbiddenLand?.Baseline is null ||
            world.Heroes.Count == 0 || world.Heroes.Any(block => block.BaselineChunk is null) ||
            world.Equipment.Count == 0 || world.Equipment.Any(block => block.BaselineChunk is null) ||
            world.HiddenWeapons.Count == 0 || world.HiddenWeapons.Any(block => block.BaselineChunk is null) ||
            world.SoulTools.Count == 0 || world.SoulTools.Any(block => block.BaselineChunk is null) ||
            world.DivineWings.Count == 0 || world.DivineWings.Any(block => block.BaselineChunk is null) ||
            world.SoulBones.Count == 0 || world.SoulBones.Any(block => block.BaselineChunk is null) ||
            world.SoulWeapons.Count == 0 || world.SoulWeapons.Any(block => block.BaselineChunk is null) ||
            world.StageProgress.Count == 0 || world.StageProgress.Any(block => block.BaselineChunk is null || block.StoryAttempts is null))
            throw new InvalidDataException($"Saved account {account.AccountId} has an invalid role identity or incomplete world domains.");
        var levelGifts = world.Home.Baseline.Activities.Where(entry => entry.DefinitionId == LevelGiftService.DefinitionId).ToArray();
        if (levelGifts.Length > 1 || levelGifts.Any(entry => entry.ActivityId != LevelGiftService.ActivityId || entry.WindowId != LevelGiftService.WindowId))
            throw new InvalidDataException($"Saved account {account.AccountId} has an invalid level-gift activity identity.");
        var signIn = world.Home.Baseline.Activities.Where(entry => entry.DefinitionId == SignInService.DefinitionId).ToArray();
        if (signIn.Length > 1 || signIn.Any(entry => entry.ActivityId != SignInService.ActivityId || entry.WindowId != SignInService.WindowId))
            throw new InvalidDataException($"Saved account {account.AccountId} has an invalid ordinary sign-in activity identity.");
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToArray();
        // HeroDomainProjector.ReadHero requires definition, level and exactly four awakening slots.
        // The local edition's approved common level range is 1..180.
        if (heroes.Any(hero => hero.HeroDefinitionId == 0 || hero.Level is < 1 or > 180 || hero.AwakeningItemIds.Count != 4))
            throw new InvalidDataException($"Saved account {account.AccountId} contains an invalid hero definition, level or awakening slot shape.");
        var heroIds = heroes.Select(hero => hero.HeroInstanceId).ToHashSet();
        if (heroIds.Count == 0 || heroIds.Contains(0) || heroIds.Count != heroes.Length || partners.States.Count != heroes.Length)
            throw new InvalidDataException($"Saved account {account.AccountId} has inconsistent hero and partner identities.");
        var partnerById = new Dictionary<ulong, PartnerDevelopmentState>(partners.States.Count);
        foreach (var partner in partners.States)
            if (!heroIds.Contains(partner.HeroInstanceId) || !partnerById.TryAdd(partner.HeroInstanceId, partner))
                throw new InvalidDataException($"Saved account {account.AccountId} has inconsistent hero and partner identities.");
        if (heroes.Length > PartnerCatalog.MaximumOwnedCount || (account.NextHeroInstanceId is null ? heroes.Length != 1 || !heroIds.Contains(1) :
            account.NextHeroInstanceId < 2 || heroIds.Any(id => id >= account.NextHeroInstanceId)))
            throw new InvalidDataException($"Saved account {account.AccountId} has invalid partner capacity or allocation cursor.");
        foreach (var hero in heroes)
        {
            var partner = partnerById[hero.HeroInstanceId];
            CultivationCatalog.ValidateShape(partner, hero);
            TrainingCatalog.ValidateShape(partner);
            AwakeningCatalog.ValidateShape(hero);
            PartnerCatalog.ValidateMaterialShape(hero, partner);
        }
        InventoryRewards.ValidateEquipment(account, world);
        SoulBoneService.ValidateShape(account, world);
        SoulToolService.ValidateInvestments(account,world);
        DivineWingService.ValidateInvestments(account,world);
        SoulWeaponService.ValidateInvestments(account,world);
        DressService.ValidateInvestments(account,world);
        TrainingService.ValidateInvestmentShape(account, world, partners);
        PromotionService.ValidateInvestmentShape(account, world);
        HiddenWeaponService.ValidateState(account, world, new HiddenWeaponSourceCatalog());
        RecruitService.Validate(world.Shop.Baseline);
        MailService.ValidateMailbox(world.Mailbox);

        // FormationDomainProjector.Project/ReadLineup is the login transport contract.
        var formation = world.Formation.Baseline;
        if (formation.Heroes.Count != 0 || formation.Formations.Count != 1 || formation.CombatPower == 0)
            throw new InvalidDataException($"Saved account {account.AccountId} has an invalid login formation baseline.");
        var lineup = formation.Formations[0];
        var formationError = FormationRules.Error(lineup, heroes, world.Profile.Baseline.Role.Level);
        if (formationError is not null)
            throw new InvalidDataException($"Saved account {account.AccountId}: {formationError}");

        var items = world.Inventory.Baseline.Items;
        var currencies = world.Wallet.Baseline.Currencies;
        var chapters = world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters).ToArray();
        // Original InventorySnapshot, WalletSnapshot and DungeonProgressSnapshot reject duplicate IDs.
        if (items.Select(item => item.ItemId).Distinct().Count() != items.Count ||
            currencies.Select(currency => currency.CurrencyId).Distinct().Count() != currencies.Count ||
            chapters.Select(chapter => chapter.ChapterId).Distinct().Count() != chapters.Length ||
            chapters.Any(chapter => chapter.Checkpoints.Select(stage => stage.StageId).Distinct().Count() != chapter.Checkpoints.Count))
            throw new InvalidDataException($"Saved account {account.AccountId} has duplicate inventory, currency, chapter or checkpoint IDs.");
        if (recoveryEnabled) ResourceRecovery.Validate(world);
    }

    private static void WriteSnapshot(string path, SaveData data, bool create) =>
        StoreSnapshotWrite.Publish(path, create, file => SerializeSnapshot(file, data));

    private static void SerializeSnapshot(Stream file, SaveData data, JsonSerializerOptions? options = null)
    {
        // F31 rejects v2 instead of loading and dropping newer progress during its next write.
        if (data.SchemaVersion == LegacySchemaVersion &&
            (data.Accounts.Any(a => a.FoeInvasions is not null || a.ClaimedHandbookRewardKeys is not null ||
                a.HallOfFame is not null || a.DiscoveredHandbookDefinitions is not null) ||
             data.Operations.Values.Any(operation => operation.FoeBattle is not null)))
            data.SchemaVersion = ProgressSchemaVersion;
        JsonSerializer.Serialize(file, data, options ?? SaveWriteJson);
    }

    internal static void WriteCrossDraft(string path, SaveData data)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        SerializeSnapshot(file, data);
        file.Flush(flushToDisk: true);
    }

    private static ReadOnlyMemory<byte> RenderSnapshot(SaveData data, int previousSize, JsonSerializerOptions? options = null)
    {
        // The old committed bytes remain immutable; reserve slack for normal growth and keep the exact written slice.
        var capacity = previousSize <= int.MaxValue - 4096 ? previousSize + 4096 : previousSize;
        using var buffer = new MemoryStream(capacity);
        SerializeSnapshot(buffer, data, options);
        if (!buffer.TryGetBuffer(out var written))
            throw new InvalidOperationException("Snapshot serialization did not expose its owned byte buffer.");
        return written.AsMemory();
    }

    internal Action? StageCrossSnapshot(string stage, SaveData draft)
    {
        if (!Monitor.IsEntered(_gate)) throw new InvalidOperationException("Cross publication requires its home writer lock.");
        if (_checkpoints is null)
        {
            WriteCrossDraft(stage, draft);
            _ = ValidateSnapshot(File.ReadAllBytes(stage), draft.FormationReceiptAuthority, requireAuthority: true);
            return null;
        }
        var snapshot = RenderCheckpointSnapshot(draft, _checkpoints);
        _ = DecodeAndValidateSnapshot(snapshot.Span, draft.FormationReceiptAuthority, true, _checkpoints.HistoryDictionary is { } d ? HistoryOptions(d) : Json);
        return _checkpoints.Stage(stage, snapshot);
    }
}
