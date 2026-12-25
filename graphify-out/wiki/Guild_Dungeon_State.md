# Guild Dungeon State

> 62 nodes · cohesion 0.07

## Key Concepts

- **GuildDungeonService** (50 connections) — `src/LocalEdition.Server/GuildDungeonService.Projection.cs`
- **GuildDungeonService.Start()** (43 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildDungeonService.Purchase()** (27 connections) — `src/LocalEdition.Server/GuildDungeonService.Purchase.cs`
- **GuildDungeonReceipt** (24 connections) — `src/LocalEdition.Server/GuildDungeonState.cs`
- **GuildService.GuildService()** (19 connections) — `src/LocalEdition.Server/GuildService.cs`
- **GuildDungeonService.ValidateSourceReceipts()** (18 connections) — `src/LocalEdition.Server/GuildDungeonService.Validation.cs`
- **GuildDungeonWorldState** (18 connections) — `src/LocalEdition.Server/GuildDungeonState.cs`
- **GuildDungeonService.Checkpoint()** (15 connections) — `src/LocalEdition.Server/GuildDungeonService.Projection.cs`
- **GuildDungeonService.Mutation()** (15 connections) — `src/LocalEdition.Server/GuildDungeonService.Projection.cs`
- **GuildDungeonService.ValidateCommitted()** (14 connections) — `src/LocalEdition.Server/GuildDungeonService.Validation.cs`
- **GuildDungeonService.Gate()** (13 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildDungeonService.ViewMembership()** (13 connections) — `src/LocalEdition.Server/GuildDungeonService.Projection.cs`
- **GuildDungeonDay** (12 connections) — `src/LocalEdition.Server/GuildDungeonState.cs`
- **GuildDungeonService.ValidateState()** (11 connections) — `src/LocalEdition.Server/GuildDungeonService.Validation.cs`
- **GuildDungeonService.Reject()** (9 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildDungeonService.Require()** (9 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildDungeonService.GuildDay()** (8 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildDungeonService.MemberStatistics()** (8 connections) — `src/LocalEdition.Server/GuildDungeonService.Projection.cs`
- **GuildDungeonState.cs** (8 connections) — `src/LocalEdition.Server/GuildDungeonState.cs`
- **GuildDungeonAccountDay** (8 connections) — `src/LocalEdition.Server/GuildDungeonState.cs`
- **GuildDungeonService.IsReceipt()** (7 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildDungeonService.Advance()** (6 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildDungeonService.Encounter()** (6 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildDungeonService.Hash()** (6 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildDungeonService.PlayerDay()** (6 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- *... and 37 more nodes in this community*

## Relationships

- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (42 shared connections)
- [Guild Core & Auto-Dissolve](Guild_Core_&_Auto-Dissolve.md) (17 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (13 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (13 shared connections)
- [Guild War State & Observation](Guild_War_State_&_Observation.md) (8 shared connections)
- [Guild Dungeon Reset Service](Guild_Dungeon_Reset_Service.md) (7 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (7 shared connections)
- [Guild Boss Service & Validation](Guild_Boss_Service_&_Validation.md) (7 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (6 shared connections)
- [Guild Timed Shop State](Guild_Timed_Shop_State.md) (6 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (6 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (4 shared connections)

## Source Files

- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/GuildDungeonService.Projection.cs`
- `src/LocalEdition.Server/GuildDungeonService.Purchase.cs`
- `src/LocalEdition.Server/GuildDungeonService.Validation.cs`
- `src/LocalEdition.Server/GuildDungeonService.cs`
- `src/LocalEdition.Server/GuildDungeonState.cs`
- `src/LocalEdition.Server/GuildDungeonTreasureService.Projection.cs`
- `src/LocalEdition.Server/GuildService.Economy.cs`
- `src/LocalEdition.Server/GuildService.cs`

## Audit Trail

- EXTRACTED: 277 (84%)
- INFERRED: 51 (16%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*