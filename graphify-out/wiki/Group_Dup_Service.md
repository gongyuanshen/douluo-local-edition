# Group Dup Service

> 8 nodes · cohesion 0.29

## Key Concepts

- **GroupDupService.AvailableInvites()** (10 connections) — `src/LocalEdition.Server/GroupDupService.Rooms.cs`
- **GroupDupService.InvitationRevision()** (7 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **GroupDupService.PublishedRevisionScore()** (7 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **GroupDupService.TryCrossService()** (6 connections) — `src/LocalEdition.Server/CrossP3bSeams.cs`
- **GroupDupService.GetState()** (6 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **CachedWeekScore** (4 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **GetGroupDupStateResponse** (2 connections)
- **CachedWeekScore.CachedWeekScore()** (2 connections) — `src/LocalEdition.Server/GroupDupService.cs`

## Relationships

- [Group Dungeon Match & Purchase](Group_Dungeon_Match_&_Purchase.md) (8 shared connections)
- [Group Dup State](Group_Dup_State.md) (4 shared connections)
- [Cross-Server Group Dungeon](Cross-Server_Group_Dungeon.md) (3 shared connections)
- [Dragon Legend Week Mail Service](Dragon_Legend_Week_Mail_Service.md) (2 shared connections)
- [Group Dup Service Rooms](Group_Dup_Service_Rooms.md) (2 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (2 shared connections)
- [Group Dup Purchase Protocol](Group_Dup_Purchase_Protocol.md) (1 shared connections)
- [Group Dup Week Mail Service](Group_Dup_Week_Mail_Service.md) (1 shared connections)
- [TCP Gateway Session & Workers](TCP_Gateway_Session_&_Workers.md) (1 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (1 shared connections)
- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (1 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/CrossP3bSeams.cs`
- `src/LocalEdition.Server/GroupDupService.Rooms.cs`
- `src/LocalEdition.Server/GroupDupService.cs`

## Audit Trail

- EXTRACTED: 32 (89%)
- INFERRED: 4 (11%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*