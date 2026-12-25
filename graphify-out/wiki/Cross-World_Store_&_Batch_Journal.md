# Cross-World Store & Batch Journal

> 89 nodes · cohesion 0.05

## Key Concepts

- **CrossSaveData** (124 connections) — `src/LocalEdition.Server/CrossFoundationState.cs`
- **CrossWorldStore** (58 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossWorldStore.CommitWithZones()** (30 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossBatchJournal.Complete()** (24 connections) — `src/LocalEdition.Server/CrossBatchJournal.cs`
- **ZoneCatalogEntry** (21 connections) — `src/LocalEdition.Server/CrossFoundationState.cs`
- **CrossBatchJournal.Publish()** (20 connections) — `src/LocalEdition.Server/CrossBatchJournal.cs`
- **CrossReceiptAuthority** (14 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossBatchJournal** (13 connections) — `src/LocalEdition.Server/CrossBatchJournal.cs`
- **CrossBatchJournal.Target()** (13 connections) — `src/LocalEdition.Server/CrossBatchJournal.cs`
- **CrossGroupDupService.ValidateCrossStore()** (13 connections) — `src/LocalEdition.Server/CrossGroupDupService.cs`
- **CrossBatchJournal.IntentPath()** (12 connections) — `src/LocalEdition.Server/CrossBatchJournal.cs`
- **CrossWorldStore.PublishStorageActivation()** (11 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossWorldStore.ValidateAuthorityOnDisk()** (11 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossWorldStore.ValidateSnapshot()** (11 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossWorldStore.ArchiveGroupDup()** (10 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossWorldStore.Create()** (10 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossWorldStore.DecodePublished()** (9 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossWorldStore.RecoverPendingBatch()** (9 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossGroupDupService.IsLeaderReceipt()** (8 connections) — `src/LocalEdition.Server/CrossGroupDupService.cs`
- **CrossWorldStore.ValidateGroupDupSource()** (8 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossWorldStore.WritePreparedRoot()** (8 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossBatchJournal.Recover()** (7 connections) — `src/LocalEdition.Server/CrossBatchJournal.cs`
- **CrossGroupDupArchiveSegment** (7 connections) — `src/LocalEdition.Server/CrossGroupDupArchiveStorage.cs`
- **CrossWorldStore.PendingBatchCanAffectHome()** (7 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- **CrossWorldStore.ReadSection()** (7 connections) — `src/LocalEdition.Server/CrossWorldStore.cs`
- *... and 64 more nodes in this community*

## Relationships

- [Peak Arena & Cross-World Bridge](Peak_Arena_&_Cross-World_Bridge.md) (30 shared connections)
- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (27 shared connections)
- [Cross Group Dup Archive Storage](Cross_Group_Dup_Archive_Storage.md) (18 shared connections)
- [Checkpoint Maintenance & Backup Package](Checkpoint_Maintenance_&_Backup_Package.md) (18 shared connections)
- [Save Checkpoint & History Storage](Save_Checkpoint_&_History_Storage.md) (14 shared connections)
- [Cross P3b Migrations](Cross_P3b_Migrations.md) (14 shared connections)
- [Zone Registry](Zone_Registry.md) (8 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (7 shared connections)
- [Cross-Server Hegemony Service](Cross-Server_Hegemony_Service.md) (7 shared connections)
- [Sea Trial Team Service](Sea_Trial_Team_Service.md) (7 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (5 shared connections)
- [Cross Save Set](Cross_Save_Set.md) (5 shared connections)

## Source Files

- `src/LocalEdition.Server/CrossBatchJournal.cs`
- `src/LocalEdition.Server/CrossFoundationState.cs`
- `src/LocalEdition.Server/CrossGroupDupArchiveStorage.cs`
- `src/LocalEdition.Server/CrossGroupDupService.cs`
- `src/LocalEdition.Server/CrossWorldStore.cs`

## Audit Trail

- EXTRACTED: 410 (95%)
- INFERRED: 22 (5%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*