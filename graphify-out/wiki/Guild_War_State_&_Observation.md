# Guild War State & Observation

> 149 nodes · cohesion 0.03

## Key Concepts

- **GuildWarService** (70 connections) — `src/LocalEdition.Server/GuildWarService.Battle.cs`
- **GuildWarService.Execute()** (47 connections) — `src/LocalEdition.Server/GuildWarService.cs`
- **GuildWarService.ValidateSourceReceipts()** (40 connections) — `src/LocalEdition.Server/GuildWarService.Validation.cs`
- **GuildWarWorldState** (34 connections) — `src/LocalEdition.Server/GuildWarState.cs`
- **GuildWarService.Project()** (28 connections) — `src/LocalEdition.Server/GuildWarService.Projection.cs`
- **GuildDungeonService.Day()** (25 connections) — `src/LocalEdition.Server/GuildDungeonService.cs`
- **GuildWarEventState** (18 connections) — `src/LocalEdition.Server/GuildWarState.cs`
- **GuildWarService.ValidateWithAuthorization()** (17 connections) — `src/LocalEdition.Server/GuildWarService.Validation.cs`
- **GuildWarService.Run()** (16 connections) — `src/LocalEdition.Server/GuildWarService.Battle.cs`
- **GuildWarService.ValidateWithAuthorization()** (16 connections) — `src/LocalEdition.Server/GuildWarService.Validation.cs`
- **GuildWarMemberSnapshot** (15 connections) — `src/LocalEdition.Server/GuildWarState.cs`
- **GuildWarFinalRewards.Expected()** (14 connections) — `src/LocalEdition.Server/GuildWarFinalRewards.cs`
- **GuildWarFinalRewards.SettleDue()** (14 connections) — `src/LocalEdition.Server/GuildWarFinalRewards.cs`
- **GuildWarService.Apply()** (14 connections) — `src/LocalEdition.Server/GuildWarService.cs`
- **GuildWarService.Capture()** (14 connections) — `src/LocalEdition.Server/GuildWarService.cs`
- **GuildWarService.Require()** (14 connections) — `src/LocalEdition.Server/GuildWarService.cs`
- **GuildWarService.GetCity()** (14 connections) — `src/LocalEdition.Server/GuildWarService.Projection.cs`
- **GuildWarService.GetState()** (14 connections) — `src/LocalEdition.Server/GuildWarService.Projection.cs`
- **GuildWarState.cs** (14 connections) — `src/LocalEdition.Server/GuildWarState.cs`
- **GuildWarService.Observe()** (13 connections) — `src/LocalEdition.Server/GuildWarService.Observation.cs`
- **GuildWarReceipt** (13 connections) — `src/LocalEdition.Server/GuildWarState.cs`
- **GuildWarFinalRewards.Validate()** (12 connections) — `src/LocalEdition.Server/GuildWarFinalRewards.cs`
- **GuildWarService.DefenseActors()** (12 connections) — `src/LocalEdition.Server/GuildWarService.Battle.cs`
- **GuildWarService.DefenseBase()** (12 connections) — `src/LocalEdition.Server/GuildWarService.Battle.cs`
- **GuildWarService.Gate()** (12 connections) — `src/LocalEdition.Server/GuildWarService.cs`
- *... and 124 more nodes in this community*

## Relationships

- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (35 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (34 shared connections)
- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (30 shared connections)
- [Guild Core & Auto-Dissolve](Guild_Core_&_Auto-Dissolve.md) (17 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (17 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (12 shared connections)
- [Guild Boss Service & Validation](Guild_Boss_Service_&_Validation.md) (11 shared connections)
- [Guild War Catalog](Guild_War_Catalog.md) (11 shared connections)
- [God King & Arena Prestige State](God_King_&_Arena_Prestige_State.md) (9 shared connections)
- [Night Market Buff Service](Night_Market_Buff_Service.md) (9 shared connections)
- [Guild Dungeon State](Guild_Dungeon_State.md) (8 shared connections)
- [Dungeon Service Foe Invasion](Dungeon_Service_Foe_Invasion.md) (8 shared connections)

## Source Files

- `src/LocalEdition.Server/DungeonBattleSimulation.cs`
- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/GuildDungeonService.cs`
- `src/LocalEdition.Server/GuildWarCatalog.cs`
- `src/LocalEdition.Server/GuildWarFinalRewards.cs`
- `src/LocalEdition.Server/GuildWarProtocol.cs`
- `src/LocalEdition.Server/GuildWarService.Battle.cs`
- `src/LocalEdition.Server/GuildWarService.Observation.cs`
- `src/LocalEdition.Server/GuildWarService.Projection.cs`
- `src/LocalEdition.Server/GuildWarService.Validation.cs`
- `src/LocalEdition.Server/GuildWarService.cs`
- `src/LocalEdition.Server/GuildWarState.cs`

## Audit Trail

- EXTRACTED: 590 (89%)
- INFERRED: 71 (11%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*