# Banxia Retirement & Cross Migrations

> 121 nodes · cohesion 0.04

## Key Concepts

- **LocalStore.Commit()** (93 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.Read()** (50 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **CrossFoundationMigration.Apply()** (33 connections) — `src/LocalEdition.Server/CrossFoundationMigration.cs`
- **ZoneStoreBootstrap.CreateSecondaryZoneStore()** (32 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **FriendEnergyMigration.Apply()** (28 connections) — `src/LocalEdition.Server/FriendEnergyMigration.cs`
- **TemporaryVipService.HasDue()** (28 connections) — `src/LocalEdition.Server/TemporaryVipService.cs`
- **GuildAutoDissolveMigration.Apply()** (26 connections) — `src/LocalEdition.Server/GuildAutoDissolveMigration.cs`
- **FestivalPlayerSendMigration.Apply()** (24 connections) — `src/LocalEdition.Server/FestivalPlayerSendMigration.cs`
- **LuckyDrawMigration.Apply()** (24 connections) — `src/LocalEdition.Server/LuckyDrawMigration.cs`
- **SoulBoneRobPvpMigration.Apply()** (24 connections) — `src/LocalEdition.Server/SoulBoneRobPvpMigration.cs`
- **DragonLegendTeamP2bMigration.Apply()** (23 connections) — `src/LocalEdition.Server/DragonLegendTeamP2bMigration.cs`
- **DressService.HasTimedDue()** (23 connections) — `src/LocalEdition.Server/DressService.TimedDressExpiry.cs`
- **FestivalActivityMigration.Apply()** (23 connections) — `src/LocalEdition.Server/FestivalActivityMigration.cs`
- **DragonLegendBotFillMigration.Apply()** (22 connections) — `src/LocalEdition.Server/DragonLegendBotFillMigration.cs`
- **LocalStore.CopyFormationAuthorityTo()** (22 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LevelGiftDiamondMigration.Apply()** (21 connections) — `src/LocalEdition.Server/LevelGiftDiamondMigration.cs`
- **LocalStore.BindTemporaryVipClock()** (20 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **P3cTourneyMigrations.TryRunOne()** (20 connections) — `src/LocalEdition.Server/P3cTourneyMigrations.cs`
- **UserBarrageMigration.Apply()** (19 connections) — `src/LocalEdition.Server/UserBarrageMigration.cs`
- **BanxiaRetirement.Apply()** (18 connections) — `src/LocalEdition.Server/BanxiaRetirement.cs`
- **BanxiaRetirement.ApplyCross()** (17 connections) — `src/LocalEdition.Server/BanxiaRetirement.cs`
- **LocalStore.BindTimedDressClock()** (17 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **BanxiaRetirement** (15 connections) — `src/LocalEdition.Server/BanxiaRetirement.cs`
- **DailyTaskService.Publish()** (12 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **BanxiaRetirement.RequireCutover()** (10 connections) — `src/LocalEdition.Server/BanxiaRetirement.cs`
- *... and 96 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (132 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (44 shared connections)
- [Save Management & Migration Loader](Save_Management_&_Migration_Loader.md) (32 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (22 shared connections)
- [Checkpoint Maintenance & Backup Package](Checkpoint_Maintenance_&_Backup_Package.md) (17 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (14 shared connections)
- [Cross P3b Migrations](Cross_P3b_Migrations.md) (13 shared connections)
- [Daily Tasks & Task Catalog](Daily_Tasks_&_Task_Catalog.md) (10 shared connections)
- [Forbidden Friend & Energy Service](Forbidden_Friend_&_Energy_Service.md) (10 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (9 shared connections)
- [Peak Arena & Cross-World Bridge](Peak_Arena_&_Cross-World_Bridge.md) (9 shared connections)
- [Festival Activity Service](Festival_Activity_Service.md) (8 shared connections)

## Source Files

- `src/LocalEdition.Server/BanxiaRetirement.cs`
- `src/LocalEdition.Server/CrossFoundationMigration.cs`
- `src/LocalEdition.Server/DailyTaskService.cs`
- `src/LocalEdition.Server/DragonLegendBotFillMigration.cs`
- `src/LocalEdition.Server/DragonLegendTeamP2bMigration.cs`
- `src/LocalEdition.Server/DressService.TimedDressExpiry.cs`
- `src/LocalEdition.Server/FestivalActivityMigration.cs`
- `src/LocalEdition.Server/FestivalPlayerSendMigration.cs`
- `src/LocalEdition.Server/FestivalPlayerSendState.cs`
- `src/LocalEdition.Server/FriendEnergyMigration.cs`
- `src/LocalEdition.Server/GuildAutoDissolveMigration.cs`
- `src/LocalEdition.Server/GuildState.cs`
- `src/LocalEdition.Server/LevelGiftDiamondMigration.cs`
- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/LuckyDrawMigration.cs`
- `src/LocalEdition.Server/LuckyDrawState.cs`
- `src/LocalEdition.Server/MigrationStoreLoader.cs`
- `src/LocalEdition.Server/P3cTourneyMigrations.cs`
- `src/LocalEdition.Server/SoulBoneRobPvpMigration.cs`
- `src/LocalEdition.Server/TemporaryVipService.cs`

## Audit Trail

- EXTRACTED: 523 (71%)
- INFERRED: 209 (29%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*