# Wonderland Checkpoint State

> 32 nodes · cohesion 0.12

## Key Concepts

- **ByteString** (240 connections)
- **WonderlandCheckpointRole** (53 connections) — `src/LocalEdition.Server/WonderlandCheckpointState.cs`
- **WonderlandCheckpointService.PlayGathering()** (18 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.Battle.cs`
- **WonderlandCheckpointService.ApplyExpandedExplorationStep()** (15 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.cs`
- **WonderlandCheckpointService.PlayRegional()** (14 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Regions.Battle.cs`
- **WonderlandCheckpointService.Play()** (13 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Battle.cs`
- **WonderlandCheckpointService.ApplyExplorationStep()** (13 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.cs`
- **WonderlandCheckpointService.Result()** (13 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointBattleFact** (12 connections) — `src/LocalEdition.Server/WonderlandCheckpointState.cs`
- **WonderlandCheckpointService.ExpandedExplorationResult()** (11 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.cs`
- **WonderlandCheckpointService.ReplayExpandedExploration()** (11 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.Validation.cs`
- **WonderlandCheckpointService.ReplayExploration()** (11 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.Validation.cs`
- **WonderlandCheckpointService.RegionalResult()** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`
- **WonderlandExplorationFact** (9 connections) — `src/LocalEdition.Server/WonderlandExplorationState.cs`
- **WonderlandCheckpointService.BattleId()** (8 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Battle.cs`
- **ExplorationAction** (7 connections)
- **WonderlandCheckpointState.cs** (7 connections) — `src/LocalEdition.Server/WonderlandCheckpointState.cs`
- **WonderlandCheckpointService.ValidateGatheringBattle()** (6 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.Validation.cs`
- **ExplorationStep** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.cs`
- **WonderlandCheckpointService.Projection()** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandRegionProgress** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointState.cs`
- **ExplorationStep** (4 connections)
- **WonderlandCheckpointService.LegacyContinuedProjection()** (4 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.LegacyExpandedProjection()** (4 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.LegacyProjection()** (4 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- *... and 7 more nodes in this community*

## Relationships

- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (75 shared connections)
- [Wonderland Checkpoint Service Exploration](Wonderland_Checkpoint_Service_Exploration.md) (25 shared connections)
- [Wonderland Checkpoint Service Gathering](Wonderland_Checkpoint_Service_Gathering.md) (21 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (16 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (15 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (10 shared connections)
- [Soul Tool Service & History](Soul_Tool_Service_&_History.md) (8 shared connections)
- [Hidden Weapon Service](Hidden_Weapon_Service.md) (7 shared connections)
- [Soul Bone Rob PvP Service](Soul_Bone_Rob_PvP_Service.md) (7 shared connections)
- [Dragon Treasure Protocol](Dragon_Treasure_Protocol.md) (6 shared connections)
- [Dragon Treasure Service Rank](Dragon_Treasure_Service_Rank.md) (6 shared connections)
- [Partner Development & Fengshen Reset](Partner_Development_&_Fengshen_Reset.md) (6 shared connections)

## Source Files

- `src/LocalEdition.Server/WonderlandCheckpointService.Battle.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.Validation.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.Validation.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.Battle.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.Validation.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Regions.Battle.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- `src/LocalEdition.Server/WonderlandCheckpointState.cs`
- `src/LocalEdition.Server/WonderlandExplorationState.cs`

## Audit Trail

- EXTRACTED: 432 (95%)
- INFERRED: 21 (5%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*