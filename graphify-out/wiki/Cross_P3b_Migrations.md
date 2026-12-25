# Cross P3b Migrations

> 42 nodes · cohesion 0.08

## Key Concepts

- **CrossDragonLegendMigration.Apply()** (35 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossFieldFightMigration.Apply()** (31 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossFoundationService.ValidateSourceReceipts()** (29 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **CrossWorldStore.Read()** (21 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossFoundationService** (20 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **CrossDragonBotFillMigration.Apply()** (19 connections) — `src/LocalEdition.Server/CrossDragonBotFillMigration.cs`
- **CrossWorldStore.Open()** (13 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossFoundationService.IsMirrorReceipt()** (13 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **CrossP3bMigrationCommon.BindFixedClocks()** (11 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossP3bMigrationCommon.EnsureNoDueAcrossZones()** (11 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **SeaTrialTeamService.ValidateHomeOperation()** (9 connections) — `src/LocalEdition.Server/SeaTrialTeamService.Battle.cs`
- **CrossFoundationService.ValidateCrossMirrorOperation()** (9 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **CrossP3bMigrationCommon** (8 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossP3bMigrationCommon.BackupCrossStore()** (8 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossP3bMigrationCommon.CheckZone()** (7 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossP3bMigrationCommon.RequirePortableShared()** (7 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossP3bMigrations.cs** (6 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **FixedClock** (6 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossFoundationService.ValidateZoneMirrorsAgainstCross()** (6 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **CrossDragonLegendActivation** (5 connections) — `src/LocalEdition.Server/CrossP3bState.cs`
- **CrossFieldFightActivation** (5 connections) — `src/LocalEdition.Server/CrossP3bState.cs`
- **CrossFoundationService.IsMirrorNamespace()** (5 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **CrossDragonLegendMigration** (4 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossFieldFightMigration** (4 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- **CrossGroupDupMigration** (4 connections) — `src/LocalEdition.Server/CrossP3bMigrations.cs`
- *... and 17 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (42 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (26 shared connections)
- [Cross-World Store & Batch Journal](Cross-World_Store_&_Batch_Journal.md) (14 shared connections)
- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (13 shared connections)
- [Checkpoint Maintenance & Backup Package](Checkpoint_Maintenance_&_Backup_Package.md) (11 shared connections)
- [Sea Trial Team Service](Sea_Trial_Team_Service.md) (6 shared connections)
- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (6 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (6 shared connections)
- [Voucher Issue Service](Voucher_Issue_Service.md) (6 shared connections)
- [Cross P3b State](Cross_P3b_State.md) (5 shared connections)
- [Peak Arena & Cross-World Bridge](Peak_Arena_&_Cross-World_Bridge.md) (5 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (5 shared connections)

## Source Files

- `src/LocalEdition.Server/CrossDragonBotFillMigration.cs`
- `src/LocalEdition.Server/CrossP3bMigrations.cs`
- `src/LocalEdition.Server/CrossP3bState.cs`
- `src/LocalEdition.Server/CrossWorldStore.cs`
- `src/LocalEdition.Server/DragonLegendBotFill.cs`
- `src/LocalEdition.Server/SeaTrialTeamService.Battle.cs`
- `src/LocalEdition.Server/WorldService.cs`
- `src/LocalEdition.Server/ZoneRegistry.cs`

## Audit Trail

- EXTRACTED: 213 (80%)
- INFERRED: 53 (20%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*