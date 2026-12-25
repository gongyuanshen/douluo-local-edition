# Mine Protocol

> 11 nodes · cohesion 0.40

## Key Concepts

- **MineService.Execute()** (28 connections) — `src/LocalEdition.Server/MineService.cs`
- **MineReceipt** (12 connections) — `src/LocalEdition.Server/MineService.cs`
- **MineProtocol.ReadContext()** (9 connections) — `src/LocalEdition.Server/MineProtocol.cs`
- **ExecuteMineCommandRequest** (7 connections)
- **MineProtocol** (6 connections) — `src/LocalEdition.Server/MineProtocol.cs`
- **MineProtocol.Reject()** (5 connections) — `src/LocalEdition.Server/MineProtocol.cs`
- **MineProtocol.Strip()** (5 connections) — `src/LocalEdition.Server/MineProtocol.cs`
- **MineService.ValidateRequest()** (5 connections) — `src/LocalEdition.Server/MineService.cs`
- **MineProtocol.Validate()** (4 connections) — `src/LocalEdition.Server/MineProtocol.cs`
- **MineProtocol.WithContext()** (4 connections) — `src/LocalEdition.Server/MineProtocol.cs`
- **MineReceipt.MineReceipt()** (2 connections) — `src/LocalEdition.Server/MineService.cs`

## Relationships

- [Mine Service Weekly](Mine_Service_Weekly.md) (10 shared connections)
- [Mine Rules](Mine_Rules.md) (7 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (3 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (3 shared connections)
- [Arena & Battle Protocol Modules](Arena_&_Battle_Protocol_Modules.md) (2 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (2 shared connections)
- [Mine Title Timing](Mine_Title_Timing.md) (2 shared connections)
- [Soul Core Battle Role Inputs](Soul_Core_Battle_Role_Inputs.md) (2 shared connections)
- [Soul Core State & Battle](Soul_Core_State_&_Battle.md) (2 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (2 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (2 shared connections)
- [Mine State](Mine_State.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/MineProtocol.cs`
- `src/LocalEdition.Server/MineService.cs`

## Audit Trail

- EXTRACTED: 60 (92%)
- INFERRED: 5 (8%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*