# Save Management & Migration Loader

> 94 nodes · cohesion 0.04

## Key Concepts

- **TimeProvider** (156 connections)
- **SaveManagement** (29 connections) — `src/LocalEdition.Server/SaveManagement.cs`
- **SaveManagement.CreateBackup()** (21 connections) — `src/LocalEdition.Server/SaveManagement.cs`
- **SoulCoreMigration.Apply()** (18 connections) — `src/LocalEdition.Server/SoulCoreMigration.cs`
- **SoulBoneRobMigration.Apply()** (17 connections) — `src/LocalEdition.Server/SoulBoneRobMigration.cs`
- **RecruitU06Migration.Apply()** (15 connections) — `src/LocalEdition.Server/RecruitU06Migration.cs`
- **SaveManagement.SaveManagement()** (14 connections) — `src/LocalEdition.Server/SaveManagement.cs`
- **BeastMigration.Apply()** (13 connections) — `src/LocalEdition.Server/BeastMigration.cs`
- **PartnerStarRetirement.Apply()** (13 connections) — `src/LocalEdition.Server/PartnerStarRetirement.cs`
- **BeastMigration.TryRun()** (12 connections) — `src/LocalEdition.Server/BeastMigration.cs`
- **PartnerRecoveryMigration.Apply()** (12 connections) — `src/LocalEdition.Server/PartnerRecoveryMigration.cs`
- **ResourceMigration.TryRun()** (12 connections) — `src/LocalEdition.Server/ResourceMigration.cs`
- **SaveManagement.DescribeSnapshot()** (11 connections) — `src/LocalEdition.Server/SaveManagement.cs`
- **SoulBoneRobMigration.TryRun()** (11 connections) — `src/LocalEdition.Server/SoulBoneRobMigration.cs`
- **WorldBossMigration.Apply()** (11 connections) — `src/LocalEdition.Server/WorldBossMigration.cs`
- **BeastExperienceMaterialMigration.TryRun()** (10 connections) — `src/LocalEdition.Server/BeastExperienceMaterialMigration.cs`
- **SixBoxDependencyMigration.TryRun()** (10 connections) — `src/LocalEdition.Server/SixBoxDependencyMigration.cs`
- **WorldBossMigration.TryRun()** (10 connections) — `src/LocalEdition.Server/WorldBossMigration.cs`
- **SaveOverview** (9 connections) — `src/LocalEdition.Server/SaveManagement.cs`
- **SoulBoneRobSaveState** (9 connections) — `src/LocalEdition.Server/SoulBoneRobState.cs`
- **BeastMigration.RequireCurrent()** (8 connections) — `src/LocalEdition.Server/BeastMigration.cs`
- **MigrationStoreLoader.BindTemporaryVipClock()** (8 connections) — `src/LocalEdition.Server/MigrationStoreLoader.cs`
- **SaveManagement.cs** (8 connections) — `src/LocalEdition.Server/SaveManagement.cs`
- **SixBoxDependencyMigration.Apply()** (8 connections) — `src/LocalEdition.Server/SixBoxDependencyMigration.cs`
- **MigrationStoreLoader** (7 connections) — `src/LocalEdition.Server/MigrationStoreLoader.cs`
- *... and 69 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (47 shared connections)
- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (32 shared connections)
- [Daily Tasks & Task Catalog](Daily_Tasks_&_Task_Catalog.md) (15 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (15 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (10 shared connections)
- [Soul Bone Rob PvP Service](Soul_Bone_Rob_PvP_Service.md) (9 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (8 shared connections)
- [Checkpoint Maintenance & Backup Package](Checkpoint_Maintenance_&_Backup_Package.md) (8 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (8 shared connections)
- [Growth Protocol Definitions](Growth_Protocol_Definitions.md) (7 shared connections)
- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (6 shared connections)
- [Hero Growth & Development Service](Hero_Growth_&_Development_Service.md) (6 shared connections)

## Source Files

- `src/LocalEdition.Server/ArenaMigration.cs`
- `src/LocalEdition.Server/BeastExperienceMaterialMigration.cs`
- `src/LocalEdition.Server/BeastMigration.cs`
- `src/LocalEdition.Server/GuildDungeonChapterRewardService.Claim.cs`
- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/MigrationStoreLoader.cs`
- `src/LocalEdition.Server/PartnerRecoveryMigration.cs`
- `src/LocalEdition.Server/PartnerStarRetirement.cs`
- `src/LocalEdition.Server/RecruitU06Migration.cs`
- `src/LocalEdition.Server/ResourceMigration.cs`
- `src/LocalEdition.Server/SaveBackupPackage.cs`
- `src/LocalEdition.Server/SaveManagement.cs`
- `src/LocalEdition.Server/SixBoxDependencyMigration.cs`
- `src/LocalEdition.Server/SoulBoneRobMigration.cs`
- `src/LocalEdition.Server/SoulBoneRobService.cs`
- `src/LocalEdition.Server/SoulBoneRobState.cs`
- `src/LocalEdition.Server/SoulCoreMigration.cs`
- `src/LocalEdition.Server/WorldBossMigration.cs`

## Audit Trail

- EXTRACTED: 434 (85%)
- INFERRED: 77 (15%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*