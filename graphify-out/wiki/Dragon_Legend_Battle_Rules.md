# Dragon Legend Battle Rules

> 67 nodes · cohesion 0.06

## Key Concepts

- **DragonLegendService.Match()** (40 connections) — `src/LocalEdition.Server/DragonLegendService.Battle.cs`
- **DragonLegendBattleRole** (25 connections) — `src/LocalEdition.Server/DragonLegendService.Battle.cs`
- **DragonLegendBotFill** (24 connections) — `src/LocalEdition.Server/DragonLegendBotFill.cs`
- **DragonLegendBattleFact** (18 connections) — `src/LocalEdition.Server/DragonLegendService.Battle.cs`
- **DragonLegendService.ValidateFrozenBattle()** (14 connections) — `src/LocalEdition.Server/DragonLegendService.Battle.cs`
- **DragonLegendBattleRules.Resolve()** (13 connections) — `src/LocalEdition.Server/DragonLegendBattleRules.cs`
- **DragonLegendFighter** (13 connections) — `src/LocalEdition.Server/DragonLegendBattleRules.cs`
- **DragonLegendService.ValidateBattleTeamBonuses()** (13 connections) — `src/LocalEdition.Server/DragonLegendService.TeamP2b.cs`
- **DragonLegendBattleRules** (12 connections) — `src/LocalEdition.Server/DragonLegendBattleRules.cs`
- **DragonLegendFight** (12 connections) — `src/LocalEdition.Server/DragonLegendBattleRules.cs`
- **DragonLegendService.ApplyFrozenMatch()** (11 connections) — `src/LocalEdition.Server/DragonLegendService.Battle.cs`
- **DragonLegendTeamBonusSummary** (11 connections) — `src/LocalEdition.Server/DragonLegendService.TeamP2b.cs`
- **DragonLegendBotFill.Fill()** (10 connections) — `src/LocalEdition.Server/DragonLegendBotFill.cs`
- **DragonLegendBotFill.ValidateFill()** (9 connections) — `src/LocalEdition.Server/DragonLegendBotFill.cs`
- **DragonLegendService.BattleRecord()** (9 connections) — `src/LocalEdition.Server/DragonLegendService.Battle.cs`
- **DragonLegendService.ComputeMatchMvps()** (9 connections) — `src/LocalEdition.Server/DragonLegendService.TeamP2b.cs`
- **DragonLegendService.ComputeTeamBonusReplay()** (9 connections) — `src/LocalEdition.Server/DragonLegendService.TeamP2b.cs`
- **DragonLegendBattleRules.Play()** (7 connections) — `src/LocalEdition.Server/DragonLegendBattleRules.cs`
- **DragonLegendBattleRules.PointAwardWithTeamBonus()** (7 connections) — `src/LocalEdition.Server/DragonLegendBattleRules.cs`
- **DragonLegendBattleRules.Replay()** (7 connections) — `src/LocalEdition.Server/DragonLegendBattleRules.cs`
- **DragonLegendBotFill.MemberView()** (7 connections) — `src/LocalEdition.Server/DragonLegendBotFill.cs`
- **DragonLegendService.BattleSettlement()** (7 connections) — `src/LocalEdition.Server/DragonLegendService.Battle.cs`
- **DragonLegendService.ComputeMatchMvpsStatic()** (6 connections) — `src/LocalEdition.Server/CrossP3bSeams.cs`
- **CrossDragonLegendBattleSeat** (6 connections) — `src/LocalEdition.Server/CrossP3bState.cs`
- **DragonLegendBattleRules.PointAward()** (6 connections) — `src/LocalEdition.Server/DragonLegendBattleRules.cs`
- *... and 42 more nodes in this community*

## Relationships

- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (36 shared connections)
- [Dragon Legend Rooms & Service](Dragon_Legend_Rooms_&_Service.md) (35 shared connections)
- [Dragon Legend Service Shop](Dragon_Legend_Service_Shop.md) (21 shared connections)
- [Arena Catalog](Arena_Catalog.md) (13 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (12 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (9 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (8 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (6 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (6 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (6 shared connections)
- [Dragon Legend State](Dragon_Legend_State.md) (5 shared connections)
- [Dragon Legend Week Mail Service](Dragon_Legend_Week_Mail_Service.md) (4 shared connections)

## Source Files

- `src/LocalEdition.Server/CrossDragonLegendService.cs`
- `src/LocalEdition.Server/CrossP3bSeams.cs`
- `src/LocalEdition.Server/CrossP3bState.cs`
- `src/LocalEdition.Server/DragonLegendBattleRules.cs`
- `src/LocalEdition.Server/DragonLegendBotFill.cs`
- `src/LocalEdition.Server/DragonLegendService.Battle.cs`
- `src/LocalEdition.Server/DragonLegendService.BotFill.cs`
- `src/LocalEdition.Server/DragonLegendService.TeamP2b.cs`
- `src/LocalEdition.Server/DragonLegendService.Validation.cs`
- `src/LocalEdition.Server/DragonLegendWeekMailService.cs`

## Audit Trail

- EXTRACTED: 295 (90%)
- INFERRED: 33 (10%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*