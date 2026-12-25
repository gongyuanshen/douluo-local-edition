# Guild Core & Auto-Dissolve

> 171 nodes · cohesion 0.03

## Key Concepts

- **GuildService** (174 connections) — `src/LocalEdition.Server/GuildService.AutoDissolve.cs`
- **GuildWorldState** (39 connections) — `src/LocalEdition.Server/GuildState.cs`
- **GuildService.Reject()** (34 connections) — `src/LocalEdition.Server/GuildService.cs`
- **GuildService.EconomyCommit()** (32 connections) — `src/LocalEdition.Server/GuildService.Economy.cs`
- **GuildRecord** (31 connections) — `src/LocalEdition.Server/GuildState.cs`
- **GuildService.Mutate()** (29 connections) — `src/LocalEdition.Server/GuildService.cs`
- **GuildService.Execute()** (28 connections) — `src/LocalEdition.Server/GuildService.cs`
- **GuildService.ExecuteFlip()** (26 connections) — `src/LocalEdition.Server/GuildService.Economy.cs`
- **GuildResearchEffects.Capture()** (25 connections) — `src/LocalEdition.Server/GuildResearchEffects.cs`
- **GuildService.Member()** (24 connections) — `src/LocalEdition.Server/GuildService.Projection.cs`
- **GuildService.CurrentMembership()** (23 connections) — `src/LocalEdition.Server/GuildService.cs`
- **GuildService.Account()** (22 connections) — `src/LocalEdition.Server/GuildService.cs`
- **GuildService.ValidateEconomyCommitted()** (20 connections) — `src/LocalEdition.Server/GuildService.EconomyValidation.cs`
- **GuildService.ValidateEconomyState()** (20 connections) — `src/LocalEdition.Server/GuildService.EconomyValidation.cs`
- **GuildService.ValidateState()** (20 connections) — `src/LocalEdition.Server/GuildService.Validation.cs`
- **GuildService.SettleNow()** (19 connections) — `src/LocalEdition.Server/GuildService.AutoDissolve.cs`
- **GuildService.Entry()** (19 connections) — `src/LocalEdition.Server/GuildService.Projection.cs`
- **GuildService.SettleDue()** (18 connections) — `src/LocalEdition.Server/GuildService.AutoDissolve.cs`
- **GuildService.ApplyEconomyEntry()** (18 connections) — `src/LocalEdition.Server/GuildService.EconomyProjection.cs`
- **GuildService.EconomyLevel()** (18 connections) — `src/LocalEdition.Server/GuildService.EconomyProjection.cs`
- **GuildService.ValidateHand()** (16 connections) — `src/LocalEdition.Server/GuildService.EconomyValidation.cs`
- **GuildService.ValidateAutoDissolveCommitted()** (16 connections) — `src/LocalEdition.Server/GuildService.Validation.cs`
- **GuildService.World()** (15 connections) — `src/LocalEdition.Server/GuildService.cs`
- **GuildService.Read()** (15 connections) — `src/LocalEdition.Server/GuildService.Projection.cs`
- **GuildService.FlipRank()** (14 connections) — `src/LocalEdition.Server/GuildService.EconomyProjection.cs`
- *... and 146 more nodes in this community*

## Relationships

- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (92 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (45 shared connections)
- [Guild Economy State](Guild_Economy_State.md) (34 shared connections)
- [Guild Dungeon State](Guild_Dungeon_State.md) (17 shared connections)
- [Guild War State & Observation](Guild_War_State_&_Observation.md) (17 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (15 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (15 shared connections)
- [Guild Boss Service & Validation](Guild_Boss_Service_&_Validation.md) (13 shared connections)
- [World Boss Guild State](World_Boss_Guild_State.md) (10 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (10 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (10 shared connections)
- [Arena & Battle Protocol Modules](Arena_&_Battle_Protocol_Modules.md) (8 shared connections)

## Source Files

- `src/LocalEdition.Server/GuildDungeonService.cs`
- `src/LocalEdition.Server/GuildDungeonTreasureService.cs`
- `src/LocalEdition.Server/GuildResearchEffects.cs`
- `src/LocalEdition.Server/GuildService.AutoDissolve.cs`
- `src/LocalEdition.Server/GuildService.Economy.cs`
- `src/LocalEdition.Server/GuildService.EconomyProjection.cs`
- `src/LocalEdition.Server/GuildService.EconomyValidation.cs`
- `src/LocalEdition.Server/GuildService.Online.cs`
- `src/LocalEdition.Server/GuildService.Projection.cs`
- `src/LocalEdition.Server/GuildService.Research.cs`
- `src/LocalEdition.Server/GuildService.ResearchProgress.cs`
- `src/LocalEdition.Server/GuildService.ResetAuthorization.cs`
- `src/LocalEdition.Server/GuildService.Validation.cs`
- `src/LocalEdition.Server/GuildService.cs`
- `src/LocalEdition.Server/GuildState.cs`

## Audit Trail

- EXTRACTED: 779 (88%)
- INFERRED: 107 (12%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*