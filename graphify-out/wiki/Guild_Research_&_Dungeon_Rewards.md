# Guild Research & Dungeon Rewards

> 112 nodes · cohesion 0.05

## Key Concepts

- **LocalStore.DecodeAndValidateSnapshot()** (278 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **GuildExpectation** (90 connections) — `src/LocalEdition.Server/GuildState.cs`
- **GuildProtocol.Read()** (49 connections) — `src/LocalEdition.Server/GuildProtocol.cs`
- **GuildProtocol.Bind()** (44 connections) — `src/LocalEdition.Server/GuildProtocol.cs`
- **GuildDungeonChapterRewardService** (43 connections) — `src/LocalEdition.Server/GuildDungeonChapterRewardService.Claim.cs`
- **GuildService.FeatureAction()** (39 connections) — `src/LocalEdition.Server/GuildService.Economy.cs`
- **GuildDungeonChapterRewardService.Claim()** (37 connections) — `src/LocalEdition.Server/GuildDungeonChapterRewardService.Claim.cs`
- **GuildResearchService.FeatureAction()** (35 connections) — `src/LocalEdition.Server/GuildResearchService.cs`
- **GuildResearchService** (32 connections) — `src/LocalEdition.Server/GuildResearchService.cs`
- **GuildService.EconomyFeatureViewCore()** (25 connections) — `src/LocalEdition.Server/GuildService.EconomyProjection.cs`
- **GuildDungeonService.View()** (23 connections) — `src/LocalEdition.Server/GuildDungeonService.Projection.cs`
- **GuildService.FeatureView()** (22 connections) — `src/LocalEdition.Server/GuildService.Projection.cs`
- **GuildProtocol.Require()** (21 connections) — `src/LocalEdition.Server/GuildProtocol.cs`
- **GuildDungeonChapterRewardService.View()** (18 connections) — `src/LocalEdition.Server/GuildDungeonChapterRewardService.Projection.cs`
- **GuildResearchWorldState** (18 connections) — `src/LocalEdition.Server/GuildResearchState.cs`
- **GuildService.Entry()** (18 connections) — `src/LocalEdition.Server/GuildService.Projection.cs`
- **GuildFeatureActionRequest** (17 connections)
- **GuildDungeonChapterRewardService.ValidateState()** (15 connections) — `src/LocalEdition.Server/GuildDungeonChapterRewardService.Validation.cs`
- **GuildResearchService.ApplyCore()** (15 connections) — `src/LocalEdition.Server/GuildResearchService.cs`
- **GuildResearchService.ValidateCommitted()** (15 connections) — `src/LocalEdition.Server/GuildResearchService.cs`
- **GuildDungeonChapterRewardWorldState** (14 connections) — `src/LocalEdition.Server/GuildDungeonChapterRewardState.cs`
- **GuildResearchService.ValidateState()** (14 connections) — `src/LocalEdition.Server/GuildResearchService.cs`
- **GuildService.Rankings()** (14 connections) — `src/LocalEdition.Server/GuildService.Rankings.cs`
- **GuildDungeonChapterRewardService.ValidateCommitted()** (12 connections) — `src/LocalEdition.Server/GuildDungeonChapterRewardService.Validation.cs`
- **GuildService.EconomyFeatureView()** (12 connections) — `src/LocalEdition.Server/GuildService.EconomyProjection.cs`
- *... and 87 more nodes in this community*

## Relationships

- [Guild Core & Auto-Dissolve](Guild_Core_&_Auto-Dissolve.md) (92 shared connections)
- [Guild Dungeon State](Guild_Dungeon_State.md) (42 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (41 shared connections)
- [Guild Timed Shop State](Guild_Timed_Shop_State.md) (39 shared connections)
- [Guild War State & Observation](Guild_War_State_&_Observation.md) (30 shared connections)
- [Guild Dungeon Reset Service](Guild_Dungeon_Reset_Service.md) (28 shared connections)
- [Guild Boss Service & Validation](Guild_Boss_Service_&_Validation.md) (24 shared connections)
- [Guild Dungeon Treasure State](Guild_Dungeon_Treasure_State.md) (21 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (20 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (18 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (17 shared connections)
- [Guild Boss Reward Service](Guild_Boss_Reward_Service.md) (17 shared connections)

## Source Files

- `src/LocalEdition.Server/BeastMigration.cs`
- `src/LocalEdition.Server/GuildDungeonChapterRewardService.Claim.cs`
- `src/LocalEdition.Server/GuildDungeonChapterRewardService.Projection.cs`
- `src/LocalEdition.Server/GuildDungeonChapterRewardService.Validation.cs`
- `src/LocalEdition.Server/GuildDungeonChapterRewardService.cs`
- `src/LocalEdition.Server/GuildDungeonChapterRewardState.cs`
- `src/LocalEdition.Server/GuildDungeonResetService.Validation.cs`
- `src/LocalEdition.Server/GuildDungeonResetService.cs`
- `src/LocalEdition.Server/GuildDungeonService.Projection.cs`
- `src/LocalEdition.Server/GuildDungeonService.cs`
- `src/LocalEdition.Server/GuildDungeonTreasureService.cs`
- `src/LocalEdition.Server/GuildProtocol.cs`
- `src/LocalEdition.Server/GuildResearchService.cs`
- `src/LocalEdition.Server/GuildResearchState.cs`
- `src/LocalEdition.Server/GuildService.Economy.cs`
- `src/LocalEdition.Server/GuildService.EconomyProjection.cs`
- `src/LocalEdition.Server/GuildService.EconomyValidation.cs`
- `src/LocalEdition.Server/GuildService.Projection.cs`
- `src/LocalEdition.Server/GuildService.Rankings.cs`
- `src/LocalEdition.Server/GuildState.cs`

## Audit Trail

- EXTRACTED: 922 (91%)
- INFERRED: 93 (9%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*