# User Barrage Service

> 32 nodes · cohesion 0.14

## Key Concepts

- **UserBarrageService** (27 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.Send()** (21 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.PollForPush()** (12 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.ValidateCommitted()** (12 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.CheckClock()** (9 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.Reject()** (8 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.Account()** (7 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.CurrentSequence()** (7 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.Require()** (7 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.ValidateState()** (7 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.IsReceipt()** (6 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.ValidateOperationSource()** (6 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.ValidateRequest()** (6 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.World()** (6 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.CreateAcceptance()** (5 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.CreateMessage()** (5 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **SendUserBarrageRequest** (4 connections)
- **UserBarrageDelivery** (4 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.Key()** (4 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageReceipt** (4 connections) — `src/LocalEdition.Server/UserBarrageState.cs`
- **UserBarrageService.Poll()** (3 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **UserBarrageService.ValidateSourceReceipts()** (3 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **PollRole** (2 connections)
- **PollRole** (2 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- **IsActivated** (2 connections) — `src/LocalEdition.Server/UserBarrageService.cs`
- *... and 7 more nodes in this community*

## Relationships

- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (8 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (6 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (5 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (4 shared connections)
- [User Barrage State](User_Barrage_State.md) (3 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (3 shared connections)
- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (3 shared connections)
- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (3 shared connections)
- [Battle Audit, Commit Events & Barrage](Battle_Audit,_Commit_Events_&_Barrage.md) (2 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (2 shared connections)
- [Social Mail Service](Social_Mail_Service.md) (2 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (2 shared connections)

## Source Files

- `src/LocalEdition.Server/UserBarrageService.cs`
- `src/LocalEdition.Server/UserBarrageState.cs`

## Audit Trail

- EXTRACTED: 108 (89%)
- INFERRED: 13 (11%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*