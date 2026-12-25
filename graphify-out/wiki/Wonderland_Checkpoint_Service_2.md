# Wonderland Checkpoint Service

> 22 nodes · cohesion 0.24

## Key Concepts

- **GetFeatureViewRequest** (45 connections)
- **GetFeatureViewResponse** (38 connections)
- **WonderlandCheckpointService.Reject()** (34 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.RequireActive()** (16 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.ReadClock()** (13 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.Role()** (12 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.ParseGatheringRequest()** (11 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.View.cs`
- **WonderlandCheckpointService.Bytes()** (11 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.GetExploration()** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.cs`
- **WonderlandCheckpointService.GetGathering()** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.cs`
- **WonderlandCheckpointService.GetLegacyCheckpoints()** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.Get()** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`
- **WorldService.BlessingView()** (6 connections) — `src/LocalEdition.Server/DivineBlessing.View.cs`
- **WonderlandCheckpointService.GatheringView()** (6 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.View.cs`
- **WonderlandCheckpointService.ExplorationView()** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.cs`
- **WonderlandCheckpointService.ValidateExplorationViewWire()** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.cs`
- **WonderlandCheckpointService.RequireGatheringUnits()** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.cs`
- **WonderlandCheckpointService.ValidateGatheringViewWire()** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.cs`
- **WonderlandCheckpointService.ValidateGatheringWire()** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.cs`
- **WonderlandCheckpointService.GatheringPoint()** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.View.cs`
- **WonderlandCheckpointService.RegionalView()** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`
- **WonderlandCheckpointService.ValidateRegionalViewWire()** (5 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`

## Relationships

- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (47 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (15 shared connections)
- [Wonderland Checkpoint Service Gathering](Wonderland_Checkpoint_Service_Gathering.md) (13 shared connections)
- [Wonderland Checkpoint State](Wonderland_Checkpoint_State.md) (6 shared connections)
- [Field Fight Service & Settlement](Field_Fight_Service_&_Settlement.md) (5 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (5 shared connections)
- [Wonderland Checkpoint Service Exploration](Wonderland_Checkpoint_Service_Exploration.md) (5 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (4 shared connections)
- [Hero Mirror Service](Hero_Mirror_Service.md) (4 shared connections)
- [Six Box Dependency State](Six_Box_Dependency_State.md) (4 shared connections)
- [Soul Tool Service & History](Soul_Tool_Service_&_History.md) (4 shared connections)
- [Divine Blessing](Divine_Blessing.md) (3 shared connections)

## Source Files

- `src/LocalEdition.Server/DivineBlessing.View.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.View.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.cs`

## Audit Trail

- EXTRACTED: 200 (92%)
- INFERRED: 17 (8%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*