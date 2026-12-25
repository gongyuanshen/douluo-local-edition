# Arena Quota & Legacy Purchase State

> 83 nodes · cohesion 0.03

## Key Concepts

- **ArenaReceipt** (37 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **ArenaWorldState** (17 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **ArenaSeat** (14 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **ArenaService.ValidateFrozenQuota()** (13 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **ArenaService.ValidatePurchaseHistory()** (13 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **ArenaEnrollment** (13 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **ArenaService.LegacyPurchases()** (12 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **ArenaService.ValidateQuotaState()** (12 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **ArenaService.FreezePeakRole()** (11 connections) — `src/LocalEdition.Server/ArenaService.PeakRoad.Ledger.cs`
- **LegacyQuota** (11 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **QuotaHistory** (11 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **ArenaState.cs** (11 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **ArenaService.OwnerQuotaInputs()** (8 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **ArenaService.NewWorld()** (6 connections) — `src/LocalEdition.Server/ArenaService.cs`
- **ArenaService.BusinessDay()** (6 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **ArenaBattleEvidence** (6 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **ArenaSeat.ArenaSeat()** (6 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **ArenaService.LegacyPurchases()** (5 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **ArenaRandomDraw** (5 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **LegacyQuota** (4 connections)
- **ArenaDailySettlement** (4 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **ArenaRankTransition** (4 connections) — `src/LocalEdition.Server/ArenaState.cs`
- **QuotaProofs** (3 connections)
- **FrozenQuotaProof** (3 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- **LegacyQuota.Add()** (3 connections) — `src/LocalEdition.Server/ArenaService.Quota.cs`
- *... and 58 more nodes in this community*

## Relationships

- [Arena Ruler & Battle Service](Arena_Ruler_&_Battle_Service.md) (39 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (5 shared connections)
- [Dungeon Service Foe Invasion](Dungeon_Service_Foe_Invasion.md) (5 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (4 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (4 shared connections)
- [Peak Road State & Ledger](Peak_Road_State_&_Ledger.md) (3 shared connections)
- [God King & Arena Prestige State](God_King_&_Arena_Prestige_State.md) (3 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (3 shared connections)
- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (2 shared connections)
- [Shop Service](Shop_Service.md) (2 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (2 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/ArenaService.PeakRoad.Ledger.cs`
- `src/LocalEdition.Server/ArenaService.Quota.cs`
- `src/LocalEdition.Server/ArenaService.cs`
- `src/LocalEdition.Server/ArenaState.cs`

## Audit Trail

- EXTRACTED: 173 (88%)
- INFERRED: 24 (12%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*