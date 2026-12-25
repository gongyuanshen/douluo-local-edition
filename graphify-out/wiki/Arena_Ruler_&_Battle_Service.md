# Arena Ruler & Battle Service

> 140 nodes · cohesion 0.05

## Key Concepts

- **ArenaService** (271 connections) — `src/LocalEdition.Server/ArenaService.Battle.cs`
- **StartupAudit** (47 connections)
- **ArenaService.Fight()** (44 connections) — `src/LocalEdition.Server/ArenaService.Battle.cs`
- **ArenaService.Reject()** (43 connections) — `src/LocalEdition.Server/ArenaService.cs`
- **ArenaService.World()** (36 connections) — `src/LocalEdition.Server/ArenaService.cs`
- **ArenaService.ValidateSource()** (36 connections) — `src/LocalEdition.Server/ArenaService.Validation.cs`
- **FormationReceiptPolicy.RequireCurrent()** (31 connections) — `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- **ArenaService.PlayRuler()** (29 connections) — `src/LocalEdition.Server/ArenaService.RulerBattle.cs`
- **ArenaService.Account()** (28 connections) — `src/LocalEdition.Server/ArenaService.cs`
- **ArenaService.SettleDue()** (28 connections) — `src/LocalEdition.Server/ArenaService.Settlement.cs`
- **ArenaService.PurchaseCore()** (27 connections) — `src/LocalEdition.Server/ArenaService.Purchase.cs`
- **ArenaService.RulerBattle()** (26 connections) — `src/LocalEdition.Server/ArenaService.RulerBattle.cs`
- **ArenaService.GodKingBattle()** (25 connections) — `src/LocalEdition.Server/ArenaService.GodKingTransactions.cs`
- **MailService.ValidateMailbox()** (24 connections) — `src/LocalEdition.Server/MailService.cs`
- **ArenaService.Hash()** (23 connections) — `src/LocalEdition.Server/ArenaService.Purchase.cs`
- **ArenaService.SaveGodKing()** (19 connections) — `src/LocalEdition.Server/ArenaService.GodKing.cs`
- **ArenaService.BuyGodKingMatches()** (17 connections) — `src/LocalEdition.Server/ArenaService.GodKingTransactions.cs`
- **ArenaService.ClaimGodKingDaily()** (17 connections) — `src/LocalEdition.Server/ArenaService.GodKingTransactions.cs`
- **ArenaService.ReadPrepared()** (17 connections) — `src/LocalEdition.Server/ArenaService.cs`
- **ArenaService.Copy()** (17 connections) — `src/LocalEdition.Server/ArenaService.Purchase.cs`
- **ArenaMigration.Apply()** (16 connections) — `src/LocalEdition.Server/ArenaMigration.cs`
- **ArenaService.SettleRulerDue()** (16 connections) — `src/LocalEdition.Server/ArenaService.Ruler.cs`
- **FormationReceiptPolicy.Validate()** (16 connections) — `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- **ArenaService.Key()** (15 connections) — `src/LocalEdition.Server/ArenaService.Purchase.cs`
- **ArenaService.ObserveGodKing()** (14 connections) — `src/LocalEdition.Server/ArenaService.GodKing.cs`
- *... and 115 more nodes in this community*

## Relationships

- [God King & Arena Prestige State](God_King_&_Arena_Prestige_State.md) (128 shared connections)
- [Peak Road State & Ledger](Peak_Road_State_&_Ledger.md) (97 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (43 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (41 shared connections)
- [Arena Quota & Legacy Purchase State](Arena_Quota_&_Legacy_Purchase_State.md) (39 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (30 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (21 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (18 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (18 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (15 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (14 shared connections)
- [Arena & Battle Protocol Modules](Arena_&_Battle_Protocol_Modules.md) (12 shared connections)

## Source Files

- `src/LocalEdition.Server/ArenaMigration.cs`
- `src/LocalEdition.Server/ArenaRulerState.cs`
- `src/LocalEdition.Server/ArenaService.Battle.cs`
- `src/LocalEdition.Server/ArenaService.Core.cs`
- `src/LocalEdition.Server/ArenaService.Gear.cs`
- `src/LocalEdition.Server/ArenaService.GodKing.cs`
- `src/LocalEdition.Server/ArenaService.GodKingSettlement.cs`
- `src/LocalEdition.Server/ArenaService.GodKingTransactions.cs`
- `src/LocalEdition.Server/ArenaService.GodKingValidation.cs`
- `src/LocalEdition.Server/ArenaService.PeakRoad.Validation.cs`
- `src/LocalEdition.Server/ArenaService.PeakRoad.cs`
- `src/LocalEdition.Server/ArenaService.Purchase.cs`
- `src/LocalEdition.Server/ArenaService.Quota.cs`
- `src/LocalEdition.Server/ArenaService.Ruler.cs`
- `src/LocalEdition.Server/ArenaService.RulerBattle.cs`
- `src/LocalEdition.Server/ArenaService.RulerValidation.cs`
- `src/LocalEdition.Server/ArenaService.Settlement.cs`
- `src/LocalEdition.Server/ArenaService.Validation.cs`
- `src/LocalEdition.Server/ArenaService.cs`
- `src/LocalEdition.Server/FormationReceiptPolicy.cs`

## Audit Trail

- EXTRACTED: 1013 (87%)
- INFERRED: 145 (13%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*