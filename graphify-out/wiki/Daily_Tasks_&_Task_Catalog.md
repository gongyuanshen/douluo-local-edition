# Daily Tasks & Task Catalog

> 85 nodes · cohesion 0.05

## Key Concepts

- **DailyTaskService** (50 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **TaskCatalog** (36 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **DailyTaskService.EnsureDay()** (29 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **DailyTaskState** (26 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **DailyTaskService.Claim()** (19 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **DailyTaskService.GetView()** (19 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **ForbiddenMigration.Apply()** (17 connections) — `src/LocalEdition.Server/ForbiddenMigration.cs`
- **TaskCatalog.ValidateState()** (16 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **DailyTaskService.EnsureDayForVersion()** (15 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **MidasMigration.TryRun()** (15 connections) — `src/LocalEdition.Server/MidasMigration.cs`
- **DailyTaskService.Project()** (13 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **TaskCatalog.TaskCatalog()** (13 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **ArenaMigration.TryRun()** (11 connections) — `src/LocalEdition.Server/ArenaMigration.cs`
- **DailyTaskMigration.TryRun()** (11 connections) — `src/LocalEdition.Server/DailyTaskMigration.cs`
- **DailyTaskService.ValidateState()** (11 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **TaskRule** (11 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **DailyTaskService.ProjectReceipt()** (10 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **FriendEnergyMigration.ValidateBefore()** (10 connections) — `src/LocalEdition.Server/FriendEnergyMigration.cs`
- **SeaTrialProgress** (10 connections) — `src/LocalEdition.Server/SeaTrialState.cs`
- **TaskView** (10 connections)
- **DailyTaskService.ReadView()** (9 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **ForbiddenMigration.ValidateBefore()** (9 connections) — `src/LocalEdition.Server/ForbiddenMigration.cs`
- **MidasMigration.Apply()** (9 connections) — `src/LocalEdition.Server/MidasMigration.cs`
- **TaskCatalog.TaskCatalog()** (9 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **DailyTaskMigration.Apply()** (8 connections) — `src/LocalEdition.Server/DailyTaskMigration.cs`
- *... and 60 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (20 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (16 shared connections)
- [Save Management & Migration Loader](Save_Management_&_Migration_Loader.md) (15 shared connections)
- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (10 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (9 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (9 shared connections)
- [God King & Arena Prestige State](God_King_&_Arena_Prestige_State.md) (8 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (8 shared connections)
- [Forbidden Friend & Energy Service](Forbidden_Friend_&_Energy_Service.md) (8 shared connections)
- [Sea Trial Service](Sea_Trial_Service.md) (7 shared connections)
- [Arena Ruler & Battle Service](Arena_Ruler_&_Battle_Service.md) (7 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (7 shared connections)

## Source Files

- `src/LocalEdition.Server/ArenaMigration.cs`
- `src/LocalEdition.Server/DailyTaskMigration.cs`
- `src/LocalEdition.Server/DailyTaskService.cs`
- `src/LocalEdition.Server/ForbiddenMigration.cs`
- `src/LocalEdition.Server/FriendEnergyMigration.cs`
- `src/LocalEdition.Server/MidasMigration.cs`
- `src/LocalEdition.Server/SeaTrialState.cs`
- `src/LocalEdition.Server/SignInService.Advanced.cs`
- `src/LocalEdition.Server/TaskCatalog.cs`

## Audit Trail

- EXTRACTED: 327 (85%)
- INFERRED: 58 (15%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*