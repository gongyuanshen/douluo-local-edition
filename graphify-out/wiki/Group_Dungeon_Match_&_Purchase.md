# Group Dungeon Match & Purchase

> 83 nodes · cohesion 0.06

## Key Concepts

- **GroupDupService** (144 connections) — `src/LocalEdition.Server/CrossP3bSeams.cs`
- **GroupDupPlayerRecord** (25 connections) — `src/LocalEdition.Server/GroupDupState.cs`
- **GroupDupService.ValidateState()** (24 connections) — `src/LocalEdition.Server/GroupDupService.Validation.cs`
- **GroupDupService.PurchaseAttempts()** (20 connections) — `src/LocalEdition.Server/GroupDupService.Purchase.cs`
- **CrossGroupDupService.SettleCrossParticipant()** (19 connections) — `src/LocalEdition.Server/CrossGroupDupService.cs`
- **GroupDupService.ValidateSourceReceipts()** (18 connections) — `src/LocalEdition.Server/GroupDupService.Validation.cs`
- **GroupDupService.ReplayPurchase()** (17 connections) — `src/LocalEdition.Server/GroupDupService.Purchase.cs`
- **GroupDupStageRule** (16 connections) — `src/LocalEdition.Server/GroupDupCatalog.cs`
- **GroupDupService.Settle()** (15 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **GroupDupService.WeeklyScore()** (13 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **GroupDupService.ValidateMatchState()** (12 connections) — `src/LocalEdition.Server/GroupDupService.Match.cs`
- **GroupDupService.DomainHash()** (12 connections) — `src/LocalEdition.Server/GroupDupService.Validation.cs`
- **GroupDupService.Day()** (10 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **GroupDupService.ActiveRoom()** (10 connections) — `src/LocalEdition.Server/GroupDupService.Rooms.cs`
- **GroupDupService.ParseBattle()** (9 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **GroupDupService.Times()** (9 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **GroupDupService.Weekday()** (9 connections) — `src/LocalEdition.Server/GroupDupService.cs`
- **GroupDupService.TicketsHash()** (9 connections) — `src/LocalEdition.Server/GroupDupService.Match.cs`
- **GroupDupService.ReadWanFaStatus()** (9 connections) — `src/LocalEdition.Server/WanFaQuickEntriesService.cs`
- **GroupDupService.RequireStateStatic()** (8 connections) — `src/LocalEdition.Server/CrossP3bSeams.cs`
- **GroupDupBattleRules.CalculateAward()** (8 connections) — `src/LocalEdition.Server/GroupDupService.Battle.cs`
- **GroupDupService.ActivatePurchases()** (8 connections) — `src/LocalEdition.Server/GroupDupService.Purchase.cs`
- **GroupDupService.RequireStage()** (8 connections) — `src/LocalEdition.Server/GroupDupService.Rooms.cs`
- **GroupDupService.RequireStage()** (8 connections) — `src/LocalEdition.Server/GroupDupService.Rooms.cs`
- **GroupDupPersonalReceipt** (8 connections) — `src/LocalEdition.Server/GroupDupState.cs`
- *... and 58 more nodes in this community*

## Relationships

- [Group Dup State](Group_Dup_State.md) (60 shared connections)
- [Group Dup Service Rooms](Group_Dup_Service_Rooms.md) (37 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (25 shared connections)
- [Group Dup Match State](Group_Dup_Match_State.md) (19 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (16 shared connections)
- [Cross-Server Group Dungeon](Cross-Server_Group_Dungeon.md) (15 shared connections)
- [Group Dup Purchase Protocol](Group_Dup_Purchase_Protocol.md) (12 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (8 shared connections)
- [Group Dup Service](Group_Dup_Service.md) (8 shared connections)
- [Group Dup Title Service](Group_Dup_Title_Service.md) (7 shared connections)
- [Dungeon Service Foe Invasion](Dungeon_Service_Foe_Invasion.md) (6 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (6 shared connections)

## Source Files

- `src/LocalEdition.Server/CrossGroupDupService.cs`
- `src/LocalEdition.Server/CrossP3bSeams.cs`
- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/GroupDupCatalog.cs`
- `src/LocalEdition.Server/GroupDupPurchaseState.cs`
- `src/LocalEdition.Server/GroupDupService.Battle.cs`
- `src/LocalEdition.Server/GroupDupService.Match.cs`
- `src/LocalEdition.Server/GroupDupService.Purchase.cs`
- `src/LocalEdition.Server/GroupDupService.Rooms.cs`
- `src/LocalEdition.Server/GroupDupService.Validation.cs`
- `src/LocalEdition.Server/GroupDupService.cs`
- `src/LocalEdition.Server/GroupDupState.cs`
- `src/LocalEdition.Server/WanFaQuickEntriesService.cs`

## Audit Trail

- EXTRACTED: 426 (90%)
- INFERRED: 46 (10%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*