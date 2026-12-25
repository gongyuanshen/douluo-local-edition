# Checkpoint Maintenance & Backup Package

> 76 nodes · cohesion 0.05

## Key Concepts

- **ZoneRegistry.OpenFromPrimary()** (29 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **DragonTreasureRankMigration.Apply()** (27 connections) — `src/LocalEdition.Server/DragonTreasureRankMigration.cs`
- **CheckpointMaintenance.UseOfflineGroup()** (20 connections) — `src/LocalEdition.Server/CheckpointMaintenance.cs`
- **CrossWorldStore.DefaultPathForPrimary()** (19 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **PartnerStarCrossRetirement.Apply()** (17 connections) — `src/LocalEdition.Server/PartnerStarCrossRetirement.cs`
- **CheckpointMaintenance** (15 connections) — `src/LocalEdition.Server/CheckpointMaintenance.cs`
- **CrossFoundationState.cs** (15 connections) — `src/LocalEdition.Server/CrossFoundationState.cs`
- **IDisposable** (14 connections)
- **CrossHostWriterLeases.Acquire()** (14 connections) — `src/LocalEdition.Server/CrossHostWriterLeases.cs`
- **CheckpointMaintenance.ChangeHistoryStorage()** (13 connections) — `src/LocalEdition.Server/CheckpointMaintenance.cs`
- **PartnerStarCrossRetirement.RequireReady()** (13 connections) — `src/LocalEdition.Server/PartnerStarCrossRetirement.cs`
- **SaveMaintenance.TryRun()** (13 connections) — `src/LocalEdition.Server/SaveMaintenance.cs`
- **SaveBackupPackage.Extract()** (12 connections) — `src/LocalEdition.Server/SaveBackupPackage.cs`
- **CheckpointMaintenance.ArchiveExpiredMail()** (11 connections) — `src/LocalEdition.Server/CheckpointMaintenance.cs`
- **SaveBackupPackage.Create()** (10 connections) — `src/LocalEdition.Server/SaveBackupPackage.cs`
- **CheckpointMaintenance.RestoreSingle()** (9 connections) — `src/LocalEdition.Server/CheckpointMaintenance.cs`
- **CheckpointMaintenance.WriteVerifiedSingleBackup()** (9 connections) — `src/LocalEdition.Server/CheckpointMaintenance.cs`
- **CrossFoundationMigration.RequireHomeZoneBinding()** (9 connections) — `src/LocalEdition.Server/CrossFoundationMigration.cs`
- **PartnerStarCrossRetirement.Inspect()** (9 connections) — `src/LocalEdition.Server/PartnerStarCrossRetirement.cs`
- **CheckpointMaintenance.VerifyPublishedHomes()** (8 connections) — `src/LocalEdition.Server/CheckpointMaintenance.cs`
- **PartnerStarCrossInputs** (8 connections) — `src/LocalEdition.Server/PartnerStarCrossRetirement.cs`
- **PartnerStarCrossRetirement** (8 connections) — `src/LocalEdition.Server/PartnerStarCrossRetirement.cs`
- **PartnerStarCrossRetirement.Capture()** (8 connections) — `src/LocalEdition.Server/PartnerStarCrossRetirement.cs`
- **SaveBackupPackage** (8 connections) — `src/LocalEdition.Server/SaveBackupPackage.cs`
- **WorldPublicationPolicy.RotateForExplicitRestore()** (8 connections) — `src/LocalEdition.Server/WorldPublicationPolicy.cs`
- *... and 51 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (32 shared connections)
- [Cross-World Store & Batch Journal](Cross-World_Store_&_Batch_Journal.md) (18 shared connections)
- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (17 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (15 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (14 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (11 shared connections)
- [Cross P3b Migrations](Cross_P3b_Migrations.md) (11 shared connections)
- [Cross Save Set](Cross_Save_Set.md) (10 shared connections)
- [Zone Registry](Zone_Registry.md) (10 shared connections)
- [Save Management & Migration Loader](Save_Management_&_Migration_Loader.md) (8 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (7 shared connections)
- [Save Checkpoint & History Storage](Save_Checkpoint_&_History_Storage.md) (5 shared connections)

## Source Files

- `src/LocalEdition.Server/CheckpointMaintenance.cs`
- `src/LocalEdition.Server/CrossFoundationMigration.cs`
- `src/LocalEdition.Server/CrossFoundationState.cs`
- `src/LocalEdition.Server/CrossHostWriterLeases.cs`
- `src/LocalEdition.Server/CrossWorldStore.cs`
- `src/LocalEdition.Server/DragonTreasureRankMigration.cs`
- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/PartnerStarCrossRetirement.cs`
- `src/LocalEdition.Server/SaveBackupPackage.cs`
- `src/LocalEdition.Server/SaveMaintenance.cs`
- `src/LocalEdition.Server/WorldPublicationPolicy.cs`
- `src/LocalEdition.Server/ZoneRegistry.cs`

## Audit Trail

- EXTRACTED: 321 (91%)
- INFERRED: 33 (9%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*