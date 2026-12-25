# Wonderland Checkpoint Service

> 59 nodes · cohesion 0.12

## Key Concepts

- **WonderlandCheckpointService** (156 connections) — `src/LocalEdition.Server/WanFaQuickEntriesService.cs`
- **ExecuteFeatureActionRequest** (72 connections)
- **ExecuteFeatureActionResponse** (62 connections)
- **WonderlandCheckpointService.ExecuteGathering()** (30 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.cs`
- **WonderlandCheckpointService.Execute()** (30 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`
- **WonderlandCheckpointService.ExecuteLegacyCheckpoints()** (29 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.ExecuteExploration()** (25 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.cs`
- **WonderlandCheckpointService.ValidateState()** (25 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Validation.cs`
- **WonderlandCheckpointService.ApplyStep()** (22 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.ValidateOperationCore()** (21 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Validation.cs`
- **WonderlandCheckpointService.ValidateSourceReceipts()** (20 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Validation.cs`
- **WonderlandCheckpointService.ApplyRegionalStep()** (19 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`
- **WonderlandCheckpointService.Key()** (18 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointTransaction** (15 connections) — `src/LocalEdition.Server/WonderlandCheckpointState.cs`
- **WonderlandCheckpointService.ValidateExpandedExplorationOperation()** (14 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.Validation.cs`
- **WonderlandCheckpointService.ValidateLegacyExplorationOperation()** (13 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.Validation.cs`
- **WonderlandCheckpointService.ValidateRegionalOperation()** (13 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Regions.Validation.cs`
- **WonderlandCheckpointService.ParseRequest()** (12 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.ParseExplorationRequest()** (11 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.cs`
- **WonderlandCheckpointService.ParseRegionalRequest()** (11 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`
- **WonderlandCheckpointService.ExplorationResult()** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.cs`
- **WonderlandCheckpointService.ReplayGatheringRegistry()** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.Validation.cs`
- **WonderlandCheckpointService.AccountHash()** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **WonderlandCheckpointService.Seal()** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.Validation.cs`
- **WonderlandCheckpointState** (10 connections) — `src/LocalEdition.Server/WonderlandCheckpointState.cs`
- *... and 34 more nodes in this community*

## Relationships

- [Wonderland Checkpoint State](Wonderland_Checkpoint_State.md) (69 shared connections)
- [Wonderland Checkpoint Service Gathering](Wonderland_Checkpoint_Service_Gathering.md) (50 shared connections)
- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (47 shared connections)
- [Wonderland Checkpoint Service Exploration](Wonderland_Checkpoint_Service_Exploration.md) (32 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (22 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (16 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (15 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (15 shared connections)
- [TianMa Racing Service & Rules](TianMa_Racing_Service_&_Rules.md) (11 shared connections)
- [Six Box Dependency State](Six_Box_Dependency_State.md) (10 shared connections)
- [Peak Road State & Ledger](Peak_Road_State_&_Ledger.md) (9 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (9 shared connections)

## Source Files

- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/WanFaQuickEntriesService.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Battle.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.Validation.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.ExpandedExploration.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.Validation.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Exploration.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.Validation.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Gathering.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Regions.Validation.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Regions.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.Validation.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- `src/LocalEdition.Server/WonderlandCheckpointState.cs`

## Audit Trail

- EXTRACTED: 551 (86%)
- INFERRED: 90 (14%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*