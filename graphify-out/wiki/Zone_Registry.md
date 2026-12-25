# Zone Registry

> 40 nodes · cohesion 0.08

## Key Concepts

- **Action** (49 connections)
- **StoreSnapshotWrite.Publish()** (15 connections) — `src/LocalEdition.Server/StoreSnapshotWrite.cs`
- **CrossSessionHub** (14 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **SessionEntry** (12 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **StoreSnapshotWrite** (8 connections) — `src/LocalEdition.Server/StoreSnapshotWrite.cs`
- **StoreSnapshotWrite.PublishCore()** (8 connections) — `src/LocalEdition.Server/StoreSnapshotWrite.cs`
- **StoreSnapshotWrite.DeleteAfterFailure()** (6 connections) — `src/LocalEdition.Server/StoreSnapshotWrite.cs`
- **StoreWriteRetry.Replace()** (6 connections) — `src/LocalEdition.Server/StoreWriteRetry.cs`
- **StoreWriteUnavailableException** (6 connections) — `src/LocalEdition.Server/StoreWriteRetry.cs`
- **FileStream** (5 connections)
- **StoreSnapshotWrite.PublishDurableCreate()** (5 connections) — `src/LocalEdition.Server/StoreSnapshotWrite.cs`
- **StoreSnapshotWrite.PublishNew()** (5 connections) — `src/LocalEdition.Server/StoreSnapshotWrite.cs`
- **StoreSnapshotWrite.RepublishUnreferenced()** (5 connections) — `src/LocalEdition.Server/StoreSnapshotWrite.cs`
- **StoreWriteRetry** (5 connections) — `src/LocalEdition.Server/StoreWriteRetry.cs`
- **CrossSessionHub.DrainPendingPushes()** (5 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **CrossSessionHub.Snapshot()** (5 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **OwnedWriterLease** (4 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **StoreSnapshotWrite.MoveFileEx()** (4 connections) — `src/LocalEdition.Server/StoreSnapshotWrite.cs`
- **StoreWriteRetry.ContinueBatch()** (4 connections) — `src/LocalEdition.Server/StoreWriteRetry.cs`
- **StoreWriteRetry.IsRefused()** (4 connections) — `src/LocalEdition.Server/StoreWriteRetry.cs`
- **CrossPushQueueFullException** (4 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **CrossSessionHub.BroadcastPush()** (4 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **IOException** (3 connections)
- **StoreWriteRetry.cs** (3 connections) — `src/LocalEdition.Server/StoreWriteRetry.cs`
- **CrossSessionHub.Enter()** (3 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- *... and 15 more nodes in this community*

## Relationships

- [Peak Arena & Cross-World Bridge](Peak_Arena_&_Cross-World_Bridge.md) (8 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (6 shared connections)
- [Cross-World Store & Batch Journal](Cross-World_Store_&_Batch_Journal.md) (6 shared connections)
- [Save Checkpoint & History Storage](Save_Checkpoint_&_History_Storage.md) (6 shared connections)
- [Checkpoint Maintenance & Backup Package](Checkpoint_Maintenance_&_Backup_Package.md) (5 shared connections)
- [TCP Gateway Session & Workers](TCP_Gateway_Session_&_Workers.md) (5 shared connections)
- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (4 shared connections)
- [Mail Service](Mail_Service.md) (3 shared connections)
- [Soul Tool Service & History](Soul_Tool_Service_&_History.md) (3 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (3 shared connections)
- [Cross Group Dup Archive Storage](Cross_Group_Dup_Archive_Storage.md) (3 shared connections)
- [Divine Blessing](Divine_Blessing.md) (2 shared connections)

## Source Files

- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/StoreSnapshotWrite.cs`
- `src/LocalEdition.Server/StoreWriteRetry.cs`
- `src/LocalEdition.Server/ZoneRegistry.cs`

## Audit Trail

- EXTRACTED: 143 (96%)
- INFERRED: 6 (4%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*