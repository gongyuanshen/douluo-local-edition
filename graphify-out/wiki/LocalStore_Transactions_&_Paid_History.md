# LocalStore Transactions & Paid History

> 89 nodes · cohesion 0.06

## Key Concepts

- **LocalStore** (271 connections) — `src/LocalEdition.Server/LocalStore.HiddenPreparation.cs`
- **Func** (205 connections)
- **LocalStore.ResolveOrCommit()** (50 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.CommitCore()** (31 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.ValidateAuthorityOnDisk()** (24 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **ActivityReceiptReadIndex.PublishedEquipmentKeys()** (17 connections) — `src/LocalEdition.Server/ActivityReceiptReadIndex.cs`
- **LocalStore.CommitPublished()** (17 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.PrepareBusinessRead()** (16 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.ResolveHiddenWeaponMutation()** (15 connections) — `src/LocalEdition.Server/LocalStore.HiddenPreparation.cs`
- **LocalStore.CommitWithBattleEquipmentKeys()** (15 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.RequireNoPendingCrossBatch()** (15 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.IsCurrentThreadInMutationOrCapture()** (13 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.ReadPublishedCore()** (13 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **ConcurrentDictionary** (12 connections)
- **LocalStore.CommitWithBattleEquipmentOwners()** (11 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.HasTimedDressExpiry()** (11 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.ResolveNoOpOrCommit()** (11 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.ResolveShopRead()** (11 connections) — `src/LocalEdition.Server/LocalStore.ShopReads.cs`
- **TemporaryVipService.ValidateBusinessTime()** (11 connections) — `src/LocalEdition.Server/TemporaryVipService.cs`
- **LocalStore.StageHistoryStorage()** (10 connections) — `src/LocalEdition.Server/LocalStore.HistoryStorage.cs`
- **LocalStore.CloneDetached()** (10 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.HasAutomaticSettlementWorkFor()** (10 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.ReadPublished()** (10 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.SettleTemporaryVipLocked()** (10 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **LocalStore.TimedDressBusinessTime()** (10 connections) — `src/LocalEdition.Server/LocalStore.cs`
- *... and 64 more nodes in this community*

## Relationships

- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (46 shared connections)
- [Save Checkpoint & History Storage](Save_Checkpoint_&_History_Storage.md) (26 shared connections)
- [Save Data Cloner](Save_Data_Cloner.md) (23 shared connections)
- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (22 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (21 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (15 shared connections)
- [Save Management & Migration Loader](Save_Management_&_Migration_Loader.md) (15 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (14 shared connections)
- [Checkpoint Maintenance & Backup Package](Checkpoint_Maintenance_&_Backup_Package.md) (14 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (13 shared connections)
- [Soul Core State & Battle](Soul_Core_State_&_Battle.md) (12 shared connections)
- [God King & Arena Prestige State](God_King_&_Arena_Prestige_State.md) (11 shared connections)

## Source Files

- `src/LocalEdition.Server/ActivityReceiptReadIndex.cs`
- `src/LocalEdition.Server/LocalStore.HiddenPreparation.cs`
- `src/LocalEdition.Server/LocalStore.HistoryStorage.cs`
- `src/LocalEdition.Server/LocalStore.PaidHistory.cs`
- `src/LocalEdition.Server/LocalStore.ShopReads.cs`
- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/RecordHashMemo.cs`
- `src/LocalEdition.Server/SaveDataCloner.cs`
- `src/LocalEdition.Server/TemporaryVipService.cs`
- `src/LocalEdition.Server/WorldPublicationPolicy.cs`

## Audit Trail

- EXTRACTED: 760 (85%)
- INFERRED: 137 (15%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*