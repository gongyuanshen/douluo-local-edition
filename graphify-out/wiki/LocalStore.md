# LocalStore

> God node · 271 connections · `src/LocalEdition.Server/LocalStore.HiddenPreparation.cs`

**Community:** [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md)

## Connections by Relation

### contains
- LocalStore.cs `EXTRACTED`
- PublishedState `EXTRACTED`
- LocalStore.HiddenPreparation.cs `EXTRACTED`
- ActiveCapture `EXTRACTED`
- OwnedWriterLease `EXTRACTED`
- LocalStore.HistoryStorage.cs `EXTRACTED`
- LocalStore.PaidHistory.cs `EXTRACTED`
- LocalStore.ShopReads.cs `EXTRACTED`

### defines
- UsesHistoryStorage `EXTRACTED`
- UsesCheckpointStorage `EXTRACTED`
- SavePath `EXTRACTED`
- SyncGate `EXTRACTED`

### method
- LocalStore.DecodeAndValidateSnapshot() `EXTRACTED`
- LocalStore.Open() `EXTRACTED`
- LocalStore.AcquireWriterLease() `EXTRACTED`
- LocalStore.Commit() `EXTRACTED`
- LocalStore.RegisterFinalReceipt() `EXTRACTED`
- LocalStore.ReadActivityProjection() `EXTRACTED`
- LocalStore.Read() `EXTRACTED`
- LocalStore.ResolveOrCommit() `EXTRACTED`
- LocalStore.ReadUnsettledProjection() `EXTRACTED`
- LocalStore.CommitCore() `EXTRACTED`
- LocalStore.ValidateAuthorityOnDisk() `EXTRACTED`
- LocalStore.CopyFormationAuthorityTo() `EXTRACTED`
- LocalStore.ValidateWorld() `EXTRACTED`
- LocalStore.FinishMutation() `EXTRACTED`
- LocalStore.BindTemporaryVipClock() `EXTRACTED`
- LocalStore.ValidateSnapshot() `EXTRACTED`
- LocalStore.CommitPublished() `EXTRACTED`
- LocalStore.BindTimedDressClock() `EXTRACTED`
- LocalStore.PrepareBusinessRead() `EXTRACTED`
- LocalStore.ResolveHiddenWeaponMutation() `EXTRACTED`
- *…and 78 more `method` connection(s) not listed (lowest-degree first to go)*

### references
- [SaveData](SaveData.md) `EXTRACTED`
- DateTimeOffset `EXTRACTED`
- Dictionary `EXTRACTED`
- [ArenaService](ArenaService.md) `EXTRACTED`
- [WorldService](WorldService.md) `EXTRACTED`
- [DragonLegendService](DragonLegendService.md) `EXTRACTED`
- [GuildService](GuildService.md) `EXTRACTED`
- DungeonService `EXTRACTED`
- ForbiddenService `EXTRACTED`
- TimeProvider `EXTRACTED`
- WonderlandCheckpointService `EXTRACTED`
- GroupDupService `EXTRACTED`
- SoulWeaponService `EXTRACTED`
- EquipmentService `EXTRACTED`
- DivineWingService `EXTRACTED`
- SoulBoneRobService `EXTRACTED`
- ShopService `EXTRACTED`
- FieldFightService `EXTRACTED`
- PartnerDevelopmentService `EXTRACTED`
- SoulToolService `EXTRACTED`
- *…and 141 more `references` connection(s) not listed (lowest-degree first to go)*

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*