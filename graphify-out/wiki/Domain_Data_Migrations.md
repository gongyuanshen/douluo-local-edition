# Domain Data Migrations

> 139 nodes · cohesion 0.06

## Key Concepts

- **DateTimeOffset** (813 connections)
- **FormationReceiptPolicy.Hash()** (395 connections) — `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- **WorldService.ReadSavedWorld()** (329 connections) — `src/LocalEdition.Server/WorldService.cs`
- **LocalStore.Open()** (101 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.AcquireWriterLease()** (98 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **SaveManagement.WriteExactBackup()** (76 connections) — `src/LocalEdition.Server/SaveManagement.cs`
- **MigrationStoreLoader.OpenForMigration()** (73 connections) — `src/LocalEdition.Server/MigrationStoreLoader.cs`
- **GuildMigrationResult** (58 connections) — `src/LocalEdition.Server/GuildMigration.cs`
- **ZoneStoreBootstrap.ApplyRemainingZoneActivations()** (48 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **WorldPublicationPolicy.RequireActive()** (38 connections) — `src/LocalEdition.Server/WorldPublicationPolicy.cs`
- **CrossGroupDupMigration.Apply()** (35 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **SeaTrialMigration.Apply()** (26 connections) — `src/LocalEdition.Server/SeaTrialMigration.cs`
- **TitleAcquisitionMigration.Apply()** (22 connections) — `src/LocalEdition.Server/TitleAcquisitionMigration.cs`
- **TitleMigration.Apply()** (22 connections) — `src/LocalEdition.Server/TitleMigration.cs`
- **GodKingMigration.Apply()** (19 connections) — `src/LocalEdition.Server/GodKingMigration.cs`
- **LocalStore.ValidateSnapshot()** (19 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **ArenaRulerMigration.Apply()** (18 connections) — `src/LocalEdition.Server/ArenaRulerMigration.cs`
- **ForbiddenDailyMigration.Apply()** (18 connections) — `src/LocalEdition.Server/ForbiddenDailyMigration.cs`
- **GuildResearchMigration.Apply()** (18 connections) — `src/LocalEdition.Server/GuildResearchMigration.cs`
- **WonderlandCheckpointMigration.Apply()** (18 connections) — `src/LocalEdition.Server/WonderlandCheckpointMigration.cs`
- **GuildEconomyMigration.Apply()** (17 connections) — `src/LocalEdition.Server/GuildEconomyMigration.cs`
- **LevelGiftExchangeMigration.Apply()** (17 connections) — `src/LocalEdition.Server/LevelGiftExchangeMigration.cs`
- **SevenDayRebateMigration.Apply()** (17 connections) — `src/LocalEdition.Server/SevenDayRebateMigration.cs`
- **DailyDungeonMigration.Apply()** (16 connections) — `src/LocalEdition.Server/DailyDungeonMigration.cs`
- **DragonLegendMigration.Apply()** (16 connections) — `src/LocalEdition.Server/DragonLegendMigration.cs`
- *... and 114 more nodes in this community*

## Relationships

- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (132 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (109 shared connections)
- [Save Management & Migration Loader](Save_Management_&_Migration_Loader.md) (47 shared connections)
- [Cross P3b Migrations](Cross_P3b_Migrations.md) (42 shared connections)
- [Peak Arena & Cross-World Bridge](Peak_Arena_&_Cross-World_Bridge.md) (40 shared connections)
- [Guild War State & Observation](Guild_War_State_&_Observation.md) (34 shared connections)
- [Checkpoint Maintenance & Backup Package](Checkpoint_Maintenance_&_Backup_Package.md) (32 shared connections)
- [Soul Core State & Battle](Soul_Core_State_&_Battle.md) (31 shared connections)
- [Arena Ruler & Battle Service](Arena_Ruler_&_Battle_Service.md) (30 shared connections)
- [Peak Road State & Ledger](Peak_Road_State_&_Ledger.md) (30 shared connections)
- [Cross-Server Group Dungeon](Cross-Server_Group_Dungeon.md) (26 shared connections)
- [Shop Service](Shop_Service.md) (26 shared connections)

## Source Files

- `src/LocalEdition.Server/ArenaRulerMigration.cs`
- `src/LocalEdition.Server/ChatMigration.cs`
- `src/LocalEdition.Server/CrossFieldFightService.cs`
- `src/LocalEdition.Server/CrossP3bMigrations.cs`
- `src/LocalEdition.Server/DailyDungeonMigration.cs`
- `src/LocalEdition.Server/DragonLegendMigration.cs`
- `src/LocalEdition.Server/DragonLegendPurchaseMigration.cs`
- `src/LocalEdition.Server/DragonLegendShopMigration.cs`
- `src/LocalEdition.Server/DragonLegendTitleMigration.cs`
- `src/LocalEdition.Server/DragonLegendWeekMailMigration.cs`
- `src/LocalEdition.Server/FieldFightMigration.cs`
- `src/LocalEdition.Server/ForbiddenDailyMigration.cs`
- `src/LocalEdition.Server/ForbiddenService.SourceReplay.cs`
- `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- `src/LocalEdition.Server/FriendlyBattleService.cs`
- `src/LocalEdition.Server/FunAnswerState.cs`
- `src/LocalEdition.Server/GodKingMigration.cs`
- `src/LocalEdition.Server/GroupDupMatchMigration.cs`
- `src/LocalEdition.Server/GroupDupMigration.cs`
- `src/LocalEdition.Server/GroupDupPurchaseMigration.cs`

## Audit Trail

- EXTRACTED: 2475 (98%)
- INFERRED: 63 (2%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*