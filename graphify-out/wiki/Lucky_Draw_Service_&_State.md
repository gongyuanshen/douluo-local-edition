# Lucky Draw Service & State

> 77 nodes · cohesion 0.05

## Key Concepts

- **LuckyDrawService** (53 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.Execute()** (24 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.RefreshHome()** (19 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ValidateSourceReceipts()** (18 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ProjectActivity()** (17 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ValidateOperation()** (16 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ObserveHomeChangeCore()** (13 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawCatalog.EvaluateWindow()** (12 connections) — `src/LocalEdition.Server/LuckyDrawCatalog.cs`
- **LuckyDrawService.ApplyDraws()** (12 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.PollHomeChange()** (12 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawMigration.IsActivated()** (11 connections) — `src/LocalEdition.Server/LuckyDrawMigration.cs`
- **LuckyDrawService.BuildActionResult()** (11 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ReplayBoxUseReceipt()** (11 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ReplayDrawReceipt()** (11 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawState.cs** (10 connections) — `src/LocalEdition.Server/LuckyDrawState.cs`
- **LuckyDrawHomeStamp** (9 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.Get()** (9 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.IsBoxUseReceipt()** (9 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ValidatePrivilegeSweepStageDrops()** (9 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ValidateStageDropOperation()** (9 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawMigration.ValidateState()** (8 connections) — `src/LocalEdition.Server/LuckyDrawMigration.cs`
- **LuckyDrawService.IsReceipt()** (8 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ValidateActionWire()** (8 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.Reject()** (7 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- **LuckyDrawService.ValidateBoxUseOperation()** (7 connections) — `src/LocalEdition.Server/LuckyDrawService.cs`
- *... and 52 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (20 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (16 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (13 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (12 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (12 shared connections)
- [Inventory Service Transactions](Inventory_Service_Transactions.md) (11 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (10 shared connections)
- [Lucky Draw Catalog](Lucky_Draw_Catalog.md) (9 shared connections)
- [Lucky Draw Service](Lucky_Draw_Service.md) (9 shared connections)
- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (7 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (6 shared connections)
- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (5 shared connections)

## Source Files

- `src/LocalEdition.Server/GatewaySession.cs`
- `src/LocalEdition.Server/LuckyDrawCatalog.cs`
- `src/LocalEdition.Server/LuckyDrawMigration.cs`
- `src/LocalEdition.Server/LuckyDrawService.cs`
- `src/LocalEdition.Server/LuckyDrawState.cs`

## Audit Trail

- EXTRACTED: 311 (93%)
- INFERRED: 23 (7%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*