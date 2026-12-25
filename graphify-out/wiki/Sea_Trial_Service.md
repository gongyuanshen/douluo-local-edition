# Sea Trial Service

> 65 nodes · cohesion 0.08

## Key Concepts

- **SeaTrialService** (65 connections) — `src/LocalEdition.Server/SeaTrialService.Transactions.cs`
- **SeaTrialService.Play()** (33 connections) — `src/LocalEdition.Server/SeaTrialService.cs`
- **SeaTrialService.Battle()** (28 connections) — `src/LocalEdition.Server/SeaTrialService.cs`
- **SeaTrialService.Mutate()** (25 connections) — `src/LocalEdition.Server/SeaTrialService.Transactions.cs`
- **SeaTrialService.ValidateSourceReceipts()** (18 connections) — `src/LocalEdition.Server/SeaTrialService.Validation.cs`
- **SeaTrialService.RequireReceipt()** (17 connections) — `src/LocalEdition.Server/SeaTrialService.Validation.cs`
- **SeaTrialService.Reject()** (15 connections) — `src/LocalEdition.Server/SeaTrialService.cs`
- **SeaTrialReceipt** (15 connections) — `src/LocalEdition.Server/SeaTrialState.cs`
- **SeaTrialService.View()** (13 connections) — `src/LocalEdition.Server/SeaTrialService.cs`
- **SeaTrialService.Read()** (13 connections) — `src/LocalEdition.Server/SeaTrialService.Validation.cs`
- **SeaTrialService.ApplyMutation()** (12 connections) — `src/LocalEdition.Server/SeaTrialService.Transactions.cs`
- **SeaTrialService.IsStage()** (11 connections) — `src/LocalEdition.Server/SeaTrialService.cs`
- **SeaTrialService.ValidateState()** (11 connections) — `src/LocalEdition.Server/SeaTrialService.Validation.cs`
- **SeaTrialService.IsChapter()** (10 connections) — `src/LocalEdition.Server/SeaTrialService.cs`
- **SeaTrialService.GetShop()** (10 connections) — `src/LocalEdition.Server/SeaTrialService.Transactions.cs`
- **SeaTrialService.PassRecords()** (10 connections) — `src/LocalEdition.Server/SeaTrialService.Transactions.cs`
- **SeaTrialService.ValidateShape()** (10 connections) — `src/LocalEdition.Server/SeaTrialService.Validation.cs`
- **SeaTrialService.ChapterPassed()** (9 connections) — `src/LocalEdition.Server/SeaTrialService.cs`
- **SeaTrialService.IsReceipt()** (9 connections) — `src/LocalEdition.Server/SeaTrialService.Validation.cs`
- **SeaTrialService.Checkpoint()** (8 connections) — `src/LocalEdition.Server/SeaTrialService.cs`
- **SeaTrialService.Initialize()** (8 connections) — `src/LocalEdition.Server/SeaTrialService.cs`
- **SeaTrialService.AchievementRows()** (8 connections) — `src/LocalEdition.Server/SeaTrialService.Transactions.cs`
- **SeaTrialService.ReconcileMutation()** (8 connections) — `src/LocalEdition.Server/SeaTrialService.Transactions.cs`
- **SeaTrialService.Shop()** (8 connections) — `src/LocalEdition.Server/SeaTrialService.Transactions.cs`
- **SeaTrialService.ValidateProgress()** (8 connections) — `src/LocalEdition.Server/SeaTrialService.Validation.cs`
- *... and 40 more nodes in this community*

## Relationships

- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (21 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (16 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (13 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (10 shared connections)
- [Sea Trial Team State](Sea_Trial_Team_State.md) (9 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (9 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (9 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (8 shared connections)
- [World Publication Policy](World_Publication_Policy.md) (7 shared connections)
- [Daily Tasks & Task Catalog](Daily_Tasks_&_Task_Catalog.md) (7 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (6 shared connections)
- [Soul Core State & Battle](Soul_Core_State_&_Battle.md) (5 shared connections)

## Source Files

- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/SeaTrialService.Transactions.cs`
- `src/LocalEdition.Server/SeaTrialService.Validation.cs`
- `src/LocalEdition.Server/SeaTrialService.cs`
- `src/LocalEdition.Server/SeaTrialState.cs`

## Audit Trail

- EXTRACTED: 328 (91%)
- INFERRED: 33 (9%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*