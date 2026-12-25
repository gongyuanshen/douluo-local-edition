# Save Checkpoint & History Storage

> 107 nodes · cohesion 0.05

## Key Concepts

- **SaveCheckpointStorage** (64 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **FormationReceiptAuthority** (32 connections) — `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- **ReadOnlyMemory** (28 connections)
- **HistorySnapshotDictionary** (27 connections) — `src/LocalEdition.Server/HistorySnapshotDictionary.cs`
- **HashingWriteStream** (26 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **LocalStore.FinishMutation()** (20 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **SaveCheckpointStorage.Materialize()** (17 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.StageSocialArchiveActivation()** (17 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.StageHistoryRoot()** (16 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.Prepare()** (15 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.WriteSegment()** (13 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **Root** (11 connections)
- **LocalStore.HistoryOptions()** (11 connections) — `src/LocalEdition.Server/LocalStore.HistoryStorage.cs`
- **FormationReceiptPolicy.LoadAuthority()** (10 connections) — `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- **SaveCheckpointStorage.Hash()** (10 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.HashValidatedPublishedRoot()** (10 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.ReadCheckpoint()** (10 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.WriteArchive()** (10 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.WritePortable()** (10 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **LocalStore.StageCrossSnapshot()** (9 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **SaveCheckpointStorage.ExportToStream()** (9 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.HasPointer()** (9 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.Prune()** (9 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **SaveCheckpointStorage.VerifyRoot()** (9 connections) — `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- **WorldCommitTiming** (9 connections) — `src/LocalEdition.Server/StoreCommitEvents.cs`
- *... and 82 more nodes in this community*

## Relationships

- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (26 shared connections)
- [Cross-World Store & Batch Journal](Cross-World_Store_&_Batch_Journal.md) (14 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (13 shared connections)
- [Record Hash Memo](Record_Hash_Memo.md) (10 shared connections)
- [TianMa Racing Service & Rules](TianMa_Racing_Service_&_Rules.md) (9 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (8 shared connections)
- [TCP Gateway Session & Workers](TCP_Gateway_Session_&_Workers.md) (6 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (6 shared connections)
- [Zone Registry](Zone_Registry.md) (6 shared connections)
- [Checkpoint Maintenance & Backup Package](Checkpoint_Maintenance_&_Backup_Package.md) (5 shared connections)
- [History Archive Storage](History_Archive_Storage.md) (4 shared connections)
- [Hidden Weapon Service](Hidden_Weapon_Service.md) (3 shared connections)

## Source Files

- `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- `src/LocalEdition.Server/HistorySnapshotDictionary.cs`
- `src/LocalEdition.Server/LocalStore.HistoryStorage.cs`
- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/SaveCheckpointStorage.cs`
- `src/LocalEdition.Server/StoreCommitEvents.cs`

## Audit Trail

- EXTRACTED: 399 (95%)
- INFERRED: 20 (5%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*