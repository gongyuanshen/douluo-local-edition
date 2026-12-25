# Mine Migration

> 18 nodes · cohesion 0.16

## Key Concepts

- **WorldService.CreateRole()** (59 connections) — `src/LocalEdition.Server/WorldService.cs`
- **MineMigration.Apply()** (22 connections) — `src/LocalEdition.Server/MineMigration.cs`
- **MineStorage.Initial()** (9 connections) — `src/LocalEdition.Server/MineStorage.cs`
- **MineActivation** (8 connections) — `src/LocalEdition.Server/MineStorage.cs`
- **SevenDayRebateService.InitializeNewRole()** (8 connections) — `src/LocalEdition.Server/SevenDayRebateService.cs`
- **WonderlandCheckpointService.InitializeNewRole()** (8 connections) — `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- **CreateRoleRequest** (7 connections)
- **WorldService.ObserveWorldInteraction()** (7 connections) — `src/LocalEdition.Server/WorldService.cs`
- **MineStorage.InitializeNewRole()** (6 connections) — `src/LocalEdition.Server/MineStorage.cs`
- **MineMigration** (5 connections) — `src/LocalEdition.Server/MineMigration.cs`
- **MineMigration.ActivationHash()** (5 connections) — `src/LocalEdition.Server/MineMigration.cs`
- **MineMigration.ValidateActivation()** (5 connections) — `src/LocalEdition.Server/MineMigration.cs`
- **TitleService.InitializeNewRole()** (5 connections) — `src/LocalEdition.Server/TitleService.cs`
- **MineMigrationResult** (3 connections) — `src/LocalEdition.Server/MineMigration.cs`
- **MineMigration.TryRun()** (2 connections) — `src/LocalEdition.Server/MineMigration.cs`
- **MineActivation.MineActivation()** (2 connections) — `src/LocalEdition.Server/MineStorage.cs`
- **CreateRoleResponse** (1 connections)
- **MineMigrationResult.MineMigrationResult()** (1 connections) — `src/LocalEdition.Server/MineMigration.cs`

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (21 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (7 shared connections)
- [Mine Service Weekly](Mine_Service_Weekly.md) (6 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (6 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (5 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (4 shared connections)
- [Temporary Vip Service](Temporary_Vip_Service.md) (3 shared connections)
- [World Service & Handbook](World_Service_&_Handbook.md) (3 shared connections)
- [Six Box Dependency State](Six_Box_Dependency_State.md) (3 shared connections)
- [Source Mine Service](Source_Mine_Service.md) (2 shared connections)
- [Zero Purchase Service](Zero_Purchase_Service.md) (2 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (2 shared connections)

## Source Files

- `src/LocalEdition.Server/MineMigration.cs`
- `src/LocalEdition.Server/MineStorage.cs`
- `src/LocalEdition.Server/SevenDayRebateService.cs`
- `src/LocalEdition.Server/TitleService.cs`
- `src/LocalEdition.Server/WonderlandCheckpointService.cs`
- `src/LocalEdition.Server/WorldService.cs`

## Audit Trail

- EXTRACTED: 127 (92%)
- INFERRED: 11 (8%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*