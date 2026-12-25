# TCP Gateway Session & Workers

> 89 nodes · cohesion 0.05

## Key Concepts

- **GatewaySession.WriteActivityPushAsync()** (25 connections) — `src/LocalEdition.Server/GatewaySession.cs`
- **Task** (24 connections)
- **CancellationToken** (23 connections)
- **ILogger** (22 connections)
- **GatewaySession.RunAsync()** (21 connections) — `src/LocalEdition.Server/GatewaySession.cs`
- **ZoneSettlement.TickWorlds()** (17 connections) — `src/LocalEdition.Server/ZoneSettlement.cs`
- **BackgroundService** (16 connections)
- **GatewayWorker** (14 connections) — `src/LocalEdition.Server/GatewayWorker.cs`
- **Stream** (13 connections)
- **GatewaySession.WriteRecoveryPushAsync()** (12 connections) — `src/LocalEdition.Server/GatewaySession.cs`
- **GatewaySession.WriteFrameAsync()** (10 connections) — `src/LocalEdition.Server/GatewaySession.cs`
- **GatewaySession.WriteArenaPushAsync()** (9 connections) — `src/LocalEdition.Server/GatewaySession.cs`
- **GatewaySession.WriteResponseAsync()** (9 connections) — `src/LocalEdition.Server/GatewaySession.cs`
- **GatewayWorker.RunSessionAsync()** (9 connections) — `src/LocalEdition.Server/GatewayWorker.cs`
- **StoreWriteRetry.Tick()** (8 connections) — `src/LocalEdition.Server/StoreWriteRetry.cs`
- **DragonLegendWeekMailWorker** (7 connections) — `src/LocalEdition.Server/DragonLegendWeekMailWorker.cs`
- **OperatorMailCycleWorker** (7 connections) — `src/LocalEdition.Server/OperatorMailCycles.cs`
- **WeekTargetSettlementWorker** (7 connections) — `src/LocalEdition.Server/WeekTargetSettlementWorker.cs`
- **ZoneSettlement.TickDungeons()** (7 connections) — `src/LocalEdition.Server/ZoneSettlement.cs`
- **ArenaSettlementWorker** (6 connections) — `src/LocalEdition.Server/ArenaService.Settlement.cs`
- **ForbiddenPatrolWorker** (6 connections) — `src/LocalEdition.Server/ForbiddenService.PatrolEvents.cs`
- **FunAnswerWorker** (6 connections) — `src/LocalEdition.Server/FunAnswerService.Settlement.cs`
- **GroupDupWeekMailWorker** (6 connections) — `src/LocalEdition.Server/GroupDupWeekMailWorker.cs`
- **GuildAutoDissolveWorker** (6 connections) — `src/LocalEdition.Server/GuildAutoDissolveWorker.cs`
- **GuildWarSettlementWorker** (6 connections) — `src/LocalEdition.Server/GuildWarSettlementWorker.cs`
- *... and 64 more nodes in this community*

## Relationships

- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (27 shared connections)
- [World Service & Handbook](World_Service_&_Handbook.md) (17 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (8 shared connections)
- [Zone Registry](Zone_Registry.md) (7 shared connections)
- [Save Checkpoint & History Storage](Save_Checkpoint_&_History_Storage.md) (6 shared connections)
- [Auth, Community & GroupDup Protocols](Auth,_Community_&_GroupDup_Protocols.md) (4 shared connections)
- [Lucky Draw Service & State](Lucky_Draw_Service_&_State.md) (4 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (4 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (3 shared connections)
- [Operator Mail Service](Operator_Mail_Service.md) (2 shared connections)
- [Partner Catalog & Hero Destiny](Partner_Catalog_&_Hero_Destiny.md) (2 shared connections)
- [Timed Dress Sync Protocol](Timed_Dress_Sync_Protocol.md) (2 shared connections)

## Source Files

- `src/LocalEdition.Server/ArenaService.Settlement.cs`
- `src/LocalEdition.Server/ArenaService.cs`
- `src/LocalEdition.Server/DragonLegendWeekMailWorker.cs`
- `src/LocalEdition.Server/ForbiddenService.PatrolEvents.cs`
- `src/LocalEdition.Server/FunAnswerService.Settlement.cs`
- `src/LocalEdition.Server/GatewaySession.cs`
- `src/LocalEdition.Server/GatewayWorker.cs`
- `src/LocalEdition.Server/GroupDupWeekMailWorker.cs`
- `src/LocalEdition.Server/GuildAutoDissolveWorker.cs`
- `src/LocalEdition.Server/GuildWarSettlementWorker.cs`
- `src/LocalEdition.Server/HorseRacingService.Settlement.cs`
- `src/LocalEdition.Server/MineService.Rankings.cs`
- `src/LocalEdition.Server/OperatorMailCycles.cs`
- `src/LocalEdition.Server/P3cTourneyMigrations.cs`
- `src/LocalEdition.Server/SourceMineSettlementWorker.cs`
- `src/LocalEdition.Server/StoreWriteRetry.cs`
- `src/LocalEdition.Server/TianMaRacingService.cs`
- `src/LocalEdition.Server/WeekTargetSettlementWorker.cs`
- `src/LocalEdition.Server/WorldBossService.cs`
- `src/LocalEdition.Server/WorldService.ActivityHints.cs`

## Audit Trail

- EXTRACTED: 269 (89%)
- INFERRED: 32 (11%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*