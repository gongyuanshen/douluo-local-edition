# AccountRecord

> God node · 800 connections · `src/LocalEdition.Server/LocalStore.cs`

**Community:** [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md)

## Connections by Relation

### calls
- GuildWarService.ValidateSourceReceipts() `INFERRED`
- SoulCoreService.ValidateFrozenCore() `INFERRED`
- SoulWeaponService.ValidateCommitted() `INFERRED`
- DressService.CheckHistoryStep() `INFERRED`
- FunAnswerService.ValidateSourceReceipts() `INFERRED`
- DailyTaskService.GetView() `INFERRED`
- DragonLegendService.ReplayShopPurchase() `INFERRED`
- GuildBossRewardService.ValidateSourceReceipts() `INFERRED`
- GuildBossService.ValidateSourceReceipts() `INFERRED`
- HeartMethodService.ValidateFrozenSource() `INFERRED`
- AccountService.Register() `INFERRED`
- GuildDungeonResetService.ValidateSourceReceipts() `INFERRED`
- GuildDungeonTreasureService.ValidateSourceReceipts() `INFERRED`
- PartnerDevelopmentService.ValidateFengshenResetSourceReceipts() `INFERRED`
- RecruitU06Service.ValidateSourceReceipts() `INFERRED`
- GuildDungeonChapterRewardService.ValidateSourceReceipts() `INFERRED`
- GuildTimedShopService.ValidateSourceReceipts() `INFERRED`
- ZoneRegistry.EnsureZoneAccountProvisioned() `INFERRED`

### contains
- LocalStore.cs `EXTRACTED`

### defines
- FoeInvasions `EXTRACTED`
- OperatorMailRoleCreatedAtMs `EXTRACTED`
- DragonTreasure `EXTRACTED`
- WeekTarget `EXTRACTED`
- TemporaryVip `EXTRACTED`
- SourceMine `EXTRACTED`
- ClaimCenter `EXTRACTED`
- ZeroPurchase `EXTRACTED`
- OpeningFund `EXTRACTED`
- MonthCard `EXTRACTED`
- VoucherBalance `EXTRACTED`
- PrivilegeInvestment `EXTRACTED`
- GroupDupRuleVersion `EXTRACTED`
- GroupDupMatchRuleVersion `EXTRACTED`
- GroupDupWeekMailRuleVersion `EXTRACTED`
- GroupDupPurchaseRuleVersion `EXTRACTED`
- GroupDupTitleRuleVersion `EXTRACTED`
- DragonLegendRuleVersion `EXTRACTED`
- DragonLegendPurchaseRuleVersion `EXTRACTED`
- DragonLegendShopRuleVersion `EXTRACTED`
- *…and 68 more `defines` connection(s) not listed (lowest-degree first to go)*

### references
- [SaveData](SaveData.md) `EXTRACTED`
- Dictionary `EXTRACTED`
- WorldService.ReadSavedWorld() `EXTRACTED`
- WorldService.RequireAccount() `EXTRACTED`
- List `EXTRACTED`
- HeroDevelopmentService.ReadRole() `EXTRACTED`
- HeartMethodService.Context() `EXTRACTED`
- DungeonService.RequireSupportedFormation() `EXTRACTED`
- SoulCoreProgress `EXTRACTED`
- SevenDayRebateSpending.DecodeGrossCost() `EXTRACTED`
- ForbiddenAccountState `EXTRACTED`
- DungeonService.ReducePrivilegeSweep() `EXTRACTED`
- HeartMethodProgress `EXTRACTED`
- ArenaRulerPeriod `EXTRACTED`
- ArenaReceipt `EXTRACTED`
- TitleState `EXTRACTED`
- ForbiddenReceipt `EXTRACTED`
- MineAccountState `EXTRACTED`
- AcquisitionRewards.Grant() `EXTRACTED`
- ArenaService.World() `EXTRACTED`
- *…and 673 more `references` connection(s) not listed (lowest-degree first to go)*

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*