# World Boss Service & Validation

> 78 nodes · cohesion 0.05

## Key Concepts

- **WorldBossService** (46 connections) — `src/LocalEdition.Server/WanFaQuickEntriesService.cs`
- **WorldBossService.Execute()** (34 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossPeriod** (26 connections) — `src/LocalEdition.Server/WorldBossState.cs`
- **WorldBossOperationReceipt** (20 connections) — `src/LocalEdition.Server/WorldBossState.cs`
- **WorldBossService.Projection()** (18 connections) — `src/LocalEdition.Server/WorldBossService.Projection.cs`
- **WorldBossService.ValidateOperation()** (16 connections) — `src/LocalEdition.Server/WorldBossService.Validation.cs`
- **WorldBossParticipant** (16 connections) — `src/LocalEdition.Server/WorldBossState.cs`
- **WorldBossWorldState** (16 connections) — `src/LocalEdition.Server/WorldBossState.cs`
- **WorldBossBattleSimulation.Run()** (14 connections) — `src/LocalEdition.Server/WorldBossBattleSimulation.cs`
- **WorldBossService.ValidateSourceReceipts()** (12 connections) — `src/LocalEdition.Server/WorldBossService.Validation.cs`
- **WorldBossService.SettleDue()** (11 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.ValidateHistory()** (11 connections) — `src/LocalEdition.Server/WorldBossService.Validation.cs`
- **WorldBossService.AddMail()** (10 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.SettleDue()** (9 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.CurrentPeriod()** (8 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.MaximumAttempts()** (8 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.ValidateTransition()** (8 connections) — `src/LocalEdition.Server/WorldBossService.Validation.cs`
- **WorldBossService.ReadWanFaStatus()** (7 connections) — `src/LocalEdition.Server/WanFaQuickEntriesService.cs`
- **WorldBossService.Parse()** (7 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.Reject()** (7 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.Copy()** (6 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.Ranked()** (6 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.ValidateShape()** (6 connections) — `src/LocalEdition.Server/WorldBossService.Validation.cs`
- **WorldBossService.NewWorld()** (5 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- **WorldBossService.RequireState()** (5 connections) — `src/LocalEdition.Server/WorldBossService.cs`
- *... and 53 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (14 shared connections)
- [World Boss Catalog](World_Boss_Catalog.md) (13 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (11 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (8 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (7 shared connections)
- [Guild Boss Service & Validation](Guild_Boss_Service_&_Validation.md) (6 shared connections)
- [World Boss Guild State](World_Boss_Guild_State.md) (6 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (5 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (5 shared connections)
- [Save Management & Migration Loader](Save_Management_&_Migration_Loader.md) (4 shared connections)
- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (4 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (3 shared connections)

## Source Files

- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/WanFaQuickEntriesService.cs`
- `src/LocalEdition.Server/WorldBossBattleSimulation.cs`
- `src/LocalEdition.Server/WorldBossCatalog.cs`
- `src/LocalEdition.Server/WorldBossService.Projection.cs`
- `src/LocalEdition.Server/WorldBossService.Validation.cs`
- `src/LocalEdition.Server/WorldBossService.cs`
- `src/LocalEdition.Server/WorldBossState.cs`

## Audit Trail

- EXTRACTED: 257 (90%)
- INFERRED: 29 (10%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*