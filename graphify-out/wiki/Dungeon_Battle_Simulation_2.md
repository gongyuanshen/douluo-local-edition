# Dungeon Battle Simulation

> 64 nodes · cohesion 0.06

## Key Concepts

- **BattleScenario** (53 connections) — `src/LocalEdition.Server/DungeonBattleSimulation.cs`
- **DungeonBattleRun** (52 connections) — `src/LocalEdition.Server/DungeonBattleSimulation.cs`
- **DungeonBattleSimulation.Simulate()** (49 connections) — `src/LocalEdition.Server/DungeonBattleSimulation.cs`
- **BattleScenario.BattleScenario()** (39 connections) — `src/LocalEdition.Server/DungeonBattleSimulation.cs`
- **BattleResult** (38 connections)
- **CrossFieldFightService.PlayCrossBattle()** (24 connections) — `src/LocalEdition.Server/CrossFieldFightService.cs`
- **GroupDupBattleRules.RunCore()** (23 connections) — `src/LocalEdition.Server/GroupDupService.Battle.cs`
- **DungeonService.PrepareCurrentBattlePlayersWithEquipmentKeys()** (22 connections) — `src/LocalEdition.Server/DungeonService.cs`
- **GroupDupBattleRules.RunCross()** (20 connections) — `src/LocalEdition.Server/GroupDupService.Battle.cs`
- **BeforeCurrentAction** (18 connections) — `src/LocalEdition.Server/SoulCoreBattleRoleInputs.cs`
- **ArenaService.PlayPeak()** (17 connections) — `src/LocalEdition.Server/ArenaService.PeakRoad.cs`
- **BeastBattleSimulation.Run()** (13 connections) — `src/LocalEdition.Server/BeastBattleSimulation.cs`
- **MineService.Play()** (13 connections) — `src/LocalEdition.Server/MineService.Battle.cs`
- **GroupDupBattleFact** (12 connections) — `src/LocalEdition.Server/GroupDupService.Battle.cs`
- **GroupDupBattleRules.RunWithCommittedEquipment()** (12 connections) — `src/LocalEdition.Server/GroupDupService.Battle.cs`
- **GroupDupBattleRules.Run()** (11 connections) — `src/LocalEdition.Server/GroupDupService.Battle.cs`
- **FrozenPvpReplay.Simulate()** (11 connections) — `src/LocalEdition.Server/PeakArenaService.cs`
- **PeakArenaService.ValidateSeasonBattles()** (11 connections) — `src/LocalEdition.Server/PeakArenaService.cs`
- **BeforeCurrentAction.BeforeCurrentAction()** (11 connections) — `src/LocalEdition.Server/SoulCoreBattleRoleInputs.cs`
- **ArenaService.Envelope()** (9 connections) — `src/LocalEdition.Server/ArenaService.Battle.cs`
- **DungeonBattleSimulation.Run()** (9 connections) — `src/LocalEdition.Server/DungeonBattleSimulation.cs`
- **DungeonBattleSimulation.Simulate()** (9 connections) — `src/LocalEdition.Server/DungeonBattleSimulation.cs`
- **CrossServerHegemonyService.SimulateHegemonyPvp()** (8 connections) — `src/LocalEdition.Server/CrossServerHegemonyService.cs`
- **DungeonService.ReadHomeBattleEquipmentKeys()** (8 connections) — `src/LocalEdition.Server/DungeonService.cs`
- **GroupDupBattleRules** (8 connections) — `src/LocalEdition.Server/GroupDupService.Battle.cs`
- *... and 39 more nodes in this community*

## Relationships

- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (44 shared connections)
- [Arena Ruler & Battle Service](Arena_Ruler_&_Battle_Service.md) (29 shared connections)
- [God King & Arena Prestige State](God_King_&_Arena_Prestige_State.md) (28 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (20 shared connections)
- [Peak Arena & Cross-World Bridge](Peak_Arena_&_Cross-World_Bridge.md) (16 shared connections)
- [Soul Bone Rob PvP Service](Soul_Bone_Rob_PvP_Service.md) (15 shared connections)
- [Wonderland Checkpoint State](Wonderland_Checkpoint_State.md) (13 shared connections)
- [Ancient Ruins State](Ancient_Ruins_State.md) (10 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (10 shared connections)
- [Guild Boss Service & Validation](Guild_Boss_Service_&_Validation.md) (10 shared connections)
- [Guild War State & Observation](Guild_War_State_&_Observation.md) (10 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (10 shared connections)

## Source Files

- `src/LocalEdition.Server/ArenaService.Battle.cs`
- `src/LocalEdition.Server/ArenaService.P3cBridge.cs`
- `src/LocalEdition.Server/ArenaService.PeakRoad.cs`
- `src/LocalEdition.Server/BeastBattleSimulation.cs`
- `src/LocalEdition.Server/CrossFieldFightService.cs`
- `src/LocalEdition.Server/CrossServerHegemonyService.cs`
- `src/LocalEdition.Server/DungeonBattleSimulation.cs`
- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/ForbiddenService.Battle.cs`
- `src/LocalEdition.Server/GroupDupCatalog.cs`
- `src/LocalEdition.Server/GroupDupService.Battle.cs`
- `src/LocalEdition.Server/MineService.Battle.cs`
- `src/LocalEdition.Server/P3cCrossWorldBridge.cs`
- `src/LocalEdition.Server/PeakArenaService.cs`
- `src/LocalEdition.Server/SoulCoreBattleRoleInputs.cs`
- `src/LocalEdition.Server/WorldBossBattleSimulation.cs`

## Audit Trail

- EXTRACTED: 361 (75%)
- INFERRED: 120 (25%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*