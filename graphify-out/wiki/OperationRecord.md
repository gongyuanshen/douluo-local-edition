# OperationRecord

> God node · 925 connections · `src/LocalEdition.Server/LocalStore.cs`

**Community:** [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md)

## Connections by Relation

### calls
- DungeonService.StartBattle() `INFERRED`
- SeaTrialTeamService.BattleOrClaim() `INFERRED`
- CrossServerHegemonyService.ExecuteAction() `INFERRED`
- GuildWarService.Execute() `INFERRED`
- GroupDupService.Mutate() `INFERRED`
- ShopService.Purchase() `INFERRED`
- GuildDungeonService.Start() `INFERRED`
- HiddenWeaponService.Mutate() `INFERRED`
- GuildBossService.Execute() `INFERRED`
- CrossDragonLegendService.SettleDueWeekMail() `INFERRED`
- CrossFieldFightService.Execute() `INFERRED`
- SoulWeaponService.Execute() `INFERRED`
- SixBoxDependencyService.ExecuteCore() `INFERRED`
- DivineWingService.Execute() `INFERRED`
- GuildDungeonChapterRewardService.Claim() `INFERRED`
- ShrekAcademyService.Execute() `INFERRED`
- DungeonService.StartFoeBattle() `INFERRED`
- SoulSpiritService.Execute() `INFERRED`
- TrainingService.Execute() `INFERRED`
- GuildDungeonTreasureService.Open() `INFERRED`
- *…and 120 more `calls` connection(s) not listed (lowest-degree first to go)*

### contains
- LocalStore.cs `EXTRACTED`
- LuckyCarnivalService.cs `EXTRACTED`
- ShopService.VipGift.cs `EXTRACTED`
- VoucherRedemptionService.Gifts.cs `EXTRACTED`
- VoucherCampaignService.cs `EXTRACTED`
- WeekTargetState.cs `EXTRACTED`

### defines
- SocialMail `EXTRACTED`
- P3cHomeCrossReceipt `EXTRACTED`
- PeakArenaHomeTx `EXTRACTED`
- HegemonyHomeAction `EXTRACTED`
- DragonTreasureReceipt `EXTRACTED`
- TemporaryVipFact `EXTRACTED`
- SevenDayRebateClaim `EXTRACTED`
- FoeBattle `EXTRACTED`
- FieldFightTransaction `EXTRACTED`
- FieldFightEvent `EXTRACTED`
- WonderlandCheckpointTransaction `EXTRACTED`
- HorseRacingBet `EXTRACTED`
- HorseRacingExtra `EXTRACTED`
- TianMaRacingBet `EXTRACTED`
- TianMaRacingExtra `EXTRACTED`
- TianMaRacingSettleEvent `EXTRACTED`
- FunAnswerReceipt `EXTRACTED`
- GroupDupReceipt `EXTRACTED`
- DragonLegendReceipt `EXTRACTED`
- GuildWarIncomePrefix `EXTRACTED`
- *…and 149 more `defines` connection(s) not listed (lowest-degree first to go)*

### references
- [SaveData](SaveData.md) `EXTRACTED`
- FormationReceiptPolicy.Current() `EXTRACTED`
- ClaimCenterService `EXTRACTED`
- LocalStore.RegisterFinalReceipt() `EXTRACTED`
- FormationReceiptPolicy.AddCurrent() `EXTRACTED`
- SevenDayRebateSpending.DecodeGrossCost() `EXTRACTED`
- FormationReceiptPolicy.RecordHash() `EXTRACTED`
- ArenaReceipt `EXTRACTED`
- ForbiddenReceipt `EXTRACTED`
- TitleCombatContext `EXTRACTED`
- DivineWingService.ValidateCommitted() `EXTRACTED`
- SoulWeaponService.ValidateCommitted() `EXTRACTED`
- MailSourceBatch `EXTRACTED`
- SoulToolService.ValidateCommittedBody() `EXTRACTED`
- SaveDataCloner `EXTRACTED`
- FieldFightService.ValidateOperation() `EXTRACTED`
- GuildDungeonReceipt `EXTRACTED`
- DressService.CheckHistoryStep() `EXTRACTED`
- DragonTreasureReceipt `EXTRACTED`
- ForbiddenPrivilegeSweepAudit `EXTRACTED`
- *…and 590 more `references` connection(s) not listed (lowest-degree first to go)*

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*