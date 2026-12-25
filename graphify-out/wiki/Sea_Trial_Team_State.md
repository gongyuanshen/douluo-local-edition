# Sea Trial Team State

> 20 nodes · cohesion 0.18

## Key Concepts

- **SeaTrialTeamService.BattleOrClaim()** (54 connections) — `src/LocalEdition.Server/SeaTrialTeamService.Battle.cs`
- **SeaTrialTeamService.IsLeaderReceipt()** (11 connections) — `src/LocalEdition.Server/SeaTrialTeamService.cs`
- **SeaTrialTeamState.cs** (10 connections) — `src/LocalEdition.Server/SeaTrialTeamState.cs`
- **StartDungeonBattleRequest** (9 connections)
- **CrossSeaTrialTeamBattleRecord** (7 connections) — `src/LocalEdition.Server/SeaTrialTeamState.cs`
- **SeaTrialTeamWire** (5 connections) — `client/quality-of-life/SeaTrialTeamWire.cs`
- **SeaTrialTeamService.ValidateCrossStore()** (5 connections) — `src/LocalEdition.Server/SeaTrialTeamService.Battle.cs`
- **SeaTrialTeamService.IsHomeReceipt()** (5 connections) — `src/LocalEdition.Server/SeaTrialTeamService.cs`
- **SeaTrialTeamWire.TryReadTeamBinding()** (4 connections) — `client/quality-of-life/SeaTrialTeamWire.cs`
- **SeaTrialTeamActorOwner** (4 connections) — `src/LocalEdition.Server/SeaTrialTeamState.cs`
- **SeaTrialTeamHomeSettlementReceipt** (4 connections) — `src/LocalEdition.Server/SeaTrialTeamState.cs`
- **SeaTrialTeamParticipantSettlement** (4 connections) — `src/LocalEdition.Server/SeaTrialTeamState.cs`
- **SeaTrialTeamWire.HasOnlyKnownOrTeamFields()** (3 connections) — `client/quality-of-life/SeaTrialTeamWire.cs`
- **SeaTrialTeamWire.StripTeamBinding()** (3 connections) — `client/quality-of-life/SeaTrialTeamWire.cs`
- **SeaTrialTeamWire.WriteTeamBinding()** (3 connections) — `client/quality-of-life/SeaTrialTeamWire.cs`
- **SeaTrialTeamService.CompressGzip()** (2 connections) — `src/LocalEdition.Server/SeaTrialTeamService.Battle.cs`
- **CrossSeaTrialTeamBattleRecord.CrossSeaTrialTeamBattleRecord()** (2 connections) — `src/LocalEdition.Server/SeaTrialTeamState.cs`
- **SeaTrialTeamActorOwner.SeaTrialTeamActorOwner()** (2 connections) — `src/LocalEdition.Server/SeaTrialTeamState.cs`
- **SeaTrialTeamHomeSettlementReceipt.SeaTrialTeamHomeSettlementReceipt()** (2 connections) — `src/LocalEdition.Server/SeaTrialTeamState.cs`
- **SeaTrialTeamParticipantSettlement.SeaTrialTeamParticipantSettlement()** (2 connections) — `src/LocalEdition.Server/SeaTrialTeamState.cs`

## Relationships

- [Sea Trial Team Service](Sea_Trial_Team_Service.md) (17 shared connections)
- [Sea Trial Service](Sea_Trial_Service.md) (9 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (5 shared connections)
- [Sea Trial Team State](Sea_Trial_Team_State.md) (5 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (4 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (4 shared connections)
- [Cross P3b Migrations](Cross_P3b_Migrations.md) (3 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (3 shared connections)
- [Sea Trial Chapter9 Extension](Sea_Trial_Chapter9_Extension.md) (3 shared connections)
- [Voucher Issue Service](Voucher_Issue_Service.md) (3 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (2 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (2 shared connections)

## Source Files

- `client/quality-of-life/SeaTrialTeamWire.cs`
- `src/LocalEdition.Server/SeaTrialTeamService.Battle.cs`
- `src/LocalEdition.Server/SeaTrialTeamService.cs`
- `src/LocalEdition.Server/SeaTrialTeamState.cs`

## Audit Trail

- EXTRACTED: 87 (81%)
- INFERRED: 20 (19%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*