# GuildService

> God node · 174 connections · `src/LocalEdition.Server/GuildService.AutoDissolve.cs`

**Community:** [Guild Core & Auto-Dissolve](Guild_Core_&_Auto-Dissolve.md)

## Connections by Relation

### calls
- GuildWarService.Execute() `INFERRED`
- GuildDungeonService.Start() `INFERRED`
- GuildBossService.Execute() `INFERRED`
- GuildDungeonChapterRewardService.Claim() `INFERRED`
- GuildDungeonTreasureService.Open() `INFERRED`
- GuildResearchService.FeatureAction() `INFERRED`
- GuildTimedShopService.FeatureAction() `INFERRED`
- GuildBossRewardService.Claim() `INFERRED`
- GuildDungeonResetService.Set() `INFERRED`
- GuildWarService.Project() `INFERRED`
- GuildDungeonService.Purchase() `INFERRED`
- GuildBossService.GetState() `INFERRED`
- GuildDungeonService.Mutation() `INFERRED`
- GuildDungeonService.ViewMembership() `INFERRED`
- GuildDungeonTreasureService.Mutation() `INFERRED`
- GuildDungeonResetService.Mutation() `INFERRED`
- GuildTimedShopService.Mutation() `INFERRED`

### contains
- ResearchHistory `EXTRACTED`
- AuthorizationHistory `EXTRACTED`
- GuildService.Economy.cs `EXTRACTED`
- GuildService.cs `EXTRACTED`
- GuildService.EconomyProjection.cs `EXTRACTED`
- Authorization `EXTRACTED`
- GuildService.EconomyValidation.cs `EXTRACTED`
- GuildService.Projection.cs `EXTRACTED`
- GuildService.Rankings.cs `EXTRACTED`
- GuildService.Validation.cs `EXTRACTED`
- GuildService.AutoDissolve.cs `EXTRACTED`
- AuthorizationChangeKind `EXTRACTED`
- AuthorizationChange `EXTRACTED`
- GuildService.Research.cs `EXTRACTED`
- GuildService.ResetAuthorization.cs `EXTRACTED`
- GuildOnlineRegistry `EXTRACTED`
- GuildService.Online.cs `EXTRACTED`
- GuildService.ResearchProgress.cs `EXTRACTED`

### defines
- IsActivated `EXTRACTED`
- OnlineState `EXTRACTED`

### method
- GuildService.FeatureAction() `EXTRACTED`
- GuildService.Reject() `EXTRACTED`
- GuildService.EconomyCommit() `EXTRACTED`
- GuildService.Mutate() `EXTRACTED`
- GuildService.Execute() `EXTRACTED`
- GuildService.ExecuteFlip() `EXTRACTED`
- GuildService.EconomyFeatureViewCore() `EXTRACTED`
- GuildService.Member() `EXTRACTED`
- GuildService.CurrentMembership() `EXTRACTED`
- GuildService.FeatureView() `EXTRACTED`
- GuildService.Account() `EXTRACTED`
- GuildService.ValidateEconomyState() `EXTRACTED`
- GuildService.ValidateEconomyCommitted() `EXTRACTED`
- GuildService.ResearchProgress() `EXTRACTED`
- GuildService.ValidateState() `EXTRACTED`
- GuildService.SettleNow() `EXTRACTED`
- GuildService.Entry() `EXTRACTED`
- GuildService.GuildService() `EXTRACTED`
- GuildService.SettleDue() `EXTRACTED`
- GuildService.EconomyLevel() `EXTRACTED`
- *…and 107 more `method` connection(s) not listed (lowest-degree first to go)*

### references
- [LocalStore](LocalStore.md) `EXTRACTED`
- [WorldService](WorldService.md) `EXTRACTED`
- Func `EXTRACTED`
- TimeProvider `EXTRACTED`
- Lazy `EXTRACTED`
- AcquisitionRewards `EXTRACTED`
- GuildDungeonCatalog `EXTRACTED`
- GuildCatalog `EXTRACTED`
- ConditionalWeakTable `EXTRACTED`
- GuildOnlineRegistry `EXTRACTED`

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*