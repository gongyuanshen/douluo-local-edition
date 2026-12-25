# Guild Boss Service & Validation

> 76 nodes · cohesion 0.06

## Key Concepts

- **GuildBossService** (50 connections) — `src/LocalEdition.Server/GuildBossService.Projection.cs`
- **GuildBossService.Execute()** (42 connections) — `src/LocalEdition.Server/GuildBossService.cs`
- **GuildBossReceipt** (19 connections) — `src/LocalEdition.Server/GuildBossState.cs`
- **GuildBossWorldState** (19 connections) — `src/LocalEdition.Server/GuildBossState.cs`
- **GuildBossService.GetState()** (18 connections) — `src/LocalEdition.Server/GuildBossService.Projection.cs`
- **GuildBossService.ValidateCommitted()** (18 connections) — `src/LocalEdition.Server/GuildBossService.Validation.cs`
- **GuildBossService.Project()** (17 connections) — `src/LocalEdition.Server/GuildBossService.Projection.cs`
- **GuildBossService.ValidateBattleSource()** (17 connections) — `src/LocalEdition.Server/GuildBossService.Validation.cs`
- **GuildBossService.ValidateSourceReceipts()** (16 connections) — `src/LocalEdition.Server/GuildBossService.Validation.cs`
- **GuildDungeonService.ValidateBattleSource()** (16 connections) — `src/LocalEdition.Server/GuildDungeonService.Validation.cs`
- **GuildResearchReceipt** (14 connections) — `src/LocalEdition.Server/GuildResearchState.cs`
- **DivineWingBattleProfile.ValidateFrozen()** (13 connections) — `src/LocalEdition.Server/DivineWingBattleProfile.cs`
- **GuildBossService.Ranks()** (13 connections) — `src/LocalEdition.Server/GuildBossService.Projection.cs`
- **GuildBossService.ValidateState()** (13 connections) — `src/LocalEdition.Server/GuildBossService.Validation.cs`
- **HiddenWeaponBattleCatalog.ValidateFrozen()** (13 connections) — `src/LocalEdition.Server/HiddenWeaponBattleCatalog.cs`
- **SoulWeaponBattleProfile.ValidateFrozen()** (13 connections) — `src/LocalEdition.Server/SoulWeaponBattleProfile.cs`
- **DressBattleProfile.ValidateFrozen()** (12 connections) — `src/LocalEdition.Server/DressBattleProfile.cs`
- **GuildBossService.Reject()** (11 connections) — `src/LocalEdition.Server/GuildBossService.cs`
- **GuildBossService.Gate()** (10 connections) — `src/LocalEdition.Server/GuildBossService.cs`
- **GuildBossRewardService.Projection()** (9 connections) — `src/LocalEdition.Server/GuildBossRewardService.cs`
- **SoulBoneRobService.RestoreBattleActor()** (9 connections) — `src/LocalEdition.Server/SoulBoneRobService.BattleValidation.cs`
- **GuildBossState** (8 connections)
- **GuildBossService.Require()** (8 connections) — `src/LocalEdition.Server/GuildBossService.cs`
- **GuildBossService.State()** (8 connections) — `src/LocalEdition.Server/GuildBossService.Projection.cs`
- **GuildBossService.PrefixClock()** (8 connections) — `src/LocalEdition.Server/GuildBossService.Validation.cs`
- *... and 51 more nodes in this community*

## Relationships

- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (30 shared connections)
- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (24 shared connections)
- [Guild Boss Reward Service](Guild_Boss_Reward_Service.md) (19 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (18 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (17 shared connections)
- [Guild Core & Auto-Dissolve](Guild_Core_&_Auto-Dissolve.md) (13 shared connections)
- [Guild War State & Observation](Guild_War_State_&_Observation.md) (11 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (10 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (8 shared connections)
- [Guild Dungeon State](Guild_Dungeon_State.md) (7 shared connections)
- [World Boss Service & Validation](World_Boss_Service_&_Validation.md) (6 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (6 shared connections)

## Source Files

- `src/LocalEdition.Server/AncientRuinsService.Validation.cs`
- `src/LocalEdition.Server/DivineWingBattleProfile.cs`
- `src/LocalEdition.Server/DressBattleProfile.cs`
- `src/LocalEdition.Server/DungeonBattleSimulation.EquipmentLate.cs`
- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/GuildBossCatalog.cs`
- `src/LocalEdition.Server/GuildBossRewardService.cs`
- `src/LocalEdition.Server/GuildBossService.Projection.cs`
- `src/LocalEdition.Server/GuildBossService.Validation.cs`
- `src/LocalEdition.Server/GuildBossService.cs`
- `src/LocalEdition.Server/GuildBossState.cs`
- `src/LocalEdition.Server/GuildDungeonService.Validation.cs`
- `src/LocalEdition.Server/GuildResearchState.cs`
- `src/LocalEdition.Server/HiddenWeaponBattleCatalog.cs`
- `src/LocalEdition.Server/MemoryMultiwaveReplay.cs`
- `src/LocalEdition.Server/SoulBoneRobService.BattleValidation.cs`
- `src/LocalEdition.Server/SoulWeaponBattleProfile.cs`
- `src/LocalEdition.Server/WorldBossService.Validation.cs`

## Audit Trail

- EXTRACTED: 367 (90%)
- INFERRED: 40 (10%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*