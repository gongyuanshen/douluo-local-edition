# Field Fight Service & Settlement

> 76 nodes · cohesion 0.09

## Key Concepts

- **FieldFightService** (77 connections) — `src/LocalEdition.Server/CrossP3bSeams.cs`
- **FieldFightService.ExecuteLocal()** (33 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightService.ValidateOperation()** (26 connections) — `src/LocalEdition.Server/FieldFightService.Validation.cs`
- **FieldFightService.ValidateState()** (22 connections) — `src/LocalEdition.Server/FieldFightService.Validation.cs`
- **FieldFightService.PrepareSettlement()** (20 connections) — `src/LocalEdition.Server/FieldFightService.Settlement.cs`
- **FieldFightState** (20 connections) — `src/LocalEdition.Server/FieldFightState.cs`
- **FieldFightService.Play()** (19 connections) — `src/LocalEdition.Server/FieldFightService.Battle.cs`
- **FieldFightBattle** (15 connections) — `src/LocalEdition.Server/FieldFightState.cs`
- **FieldFightService.Compute()** (14 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightService.GetLocal()** (13 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightSlot** (12 connections) — `src/LocalEdition.Server/FieldFightState.cs`
- **FieldFightService.ReadWanFaStatus()** (12 connections) — `src/LocalEdition.Server/WanFaQuickEntriesService.cs`
- **FieldFightService.Parse()** (11 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightService.Reject()** (11 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightState.cs** (11 connections) — `src/LocalEdition.Server/FieldFightState.cs`
- **FieldFightService.RequireAction()** (10 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightService.SettleDue()** (10 connections) — `src/LocalEdition.Server/FieldFightService.Settlement.cs`
- **FieldFightService.ValidateSourceReceipts()** (10 connections) — `src/LocalEdition.Server/FieldFightService.Validation.cs`
- **FieldFightService.Replay()** (9 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightService.Require()** (9 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightService.RequireClock()** (9 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightService.Result()** (9 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightService.Terminal()** (9 connections) — `src/LocalEdition.Server/FieldFightService.cs`
- **FieldFightService.Reward()** (9 connections) — `src/LocalEdition.Server/FieldFightService.Settlement.cs`
- **FieldFightEvent** (9 connections) — `src/LocalEdition.Server/FieldFightState.cs`
- *... and 51 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (22 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (16 shared connections)
- [Cross Field Fight Service](Cross_Field_Fight_Service.md) (13 shared connections)
- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (13 shared connections)
- [Claim Center Service](Claim_Center_Service.md) (12 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (11 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (11 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (9 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (8 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (6 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (5 shared connections)
- [Wonderland Checkpoint State](Wonderland_Checkpoint_State.md) (5 shared connections)

## Source Files

- `src/LocalEdition.Server/CrossP3bSeams.cs`
- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/FieldFightService.Battle.cs`
- `src/LocalEdition.Server/FieldFightService.Settlement.cs`
- `src/LocalEdition.Server/FieldFightService.Validation.cs`
- `src/LocalEdition.Server/FieldFightService.cs`
- `src/LocalEdition.Server/FieldFightState.cs`
- `src/LocalEdition.Server/WanFaQuickEntriesService.cs`

## Audit Trail

- EXTRACTED: 381 (92%)
- INFERRED: 31 (8%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*