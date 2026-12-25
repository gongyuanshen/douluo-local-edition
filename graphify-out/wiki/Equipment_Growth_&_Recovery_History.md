# Equipment Growth & Recovery History

> 79 nodes · cohesion 0.08

## Key Concepts

- **EquipmentService** (92 connections) — `src/LocalEdition.Server/EquipmentService.Growth.cs`
- **EquipmentService.ConfirmRecovery()** (23 connections) — `src/LocalEdition.Server/EquipmentService.Recovery.cs`
- **EquipmentService.ValidatePaidRecovery()** (22 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.Grow()** (20 connections) — `src/LocalEdition.Server/EquipmentService.Growth.cs`
- **EquipmentService.ValidatePaidHistory()** (20 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.RefineBatch()** (19 connections) — `src/LocalEdition.Server/EquipmentService.Growth.cs`
- **EquipmentService.GrowLate()** (19 connections) — `src/LocalEdition.Server/EquipmentService.Late.cs`
- **EquipmentService.ChangeLoadout()** (19 connections) — `src/LocalEdition.Server/EquipmentService.cs`
- **EquipmentService.ReplayPaidOperation()** (18 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.AllEquipment()** (16 connections) — `src/LocalEdition.Server/EquipmentService.cs`
- **EquipmentService.Reject()** (16 connections) — `src/LocalEdition.Server/EquipmentService.cs`
- **EquipmentService.Sell()** (16 connections) — `src/LocalEdition.Server/EquipmentService.Recovery.cs`
- **EquipmentService.SavePaid()** (14 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.ReadPaidLedger()** (13 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.ReplayGrowth()** (12 connections) — `src/LocalEdition.Server/EquipmentService.Growth.cs`
- **EquipmentService.ValidatePaidHistoryWithCommittedKeys()** (12 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.ValidateInvestments()** (11 connections) — `src/LocalEdition.Server/EquipmentService.cs`
- **EquipmentService.SelectUnworn()** (11 connections) — `src/LocalEdition.Server/EquipmentService.Recovery.cs`
- **EquipmentPaidReceipt** (10 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.PaidStateKey()** (10 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.ValidatePaidHistory()** (10 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.RequireEquipment()** (10 connections) — `src/LocalEdition.Server/EquipmentService.cs`
- **EquipmentService.CapturePaid()** (9 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.MarkPaid()** (9 connections) — `src/LocalEdition.Server/EquipmentService.History.cs`
- **EquipmentService.Hash()** (9 connections) — `src/LocalEdition.Server/EquipmentService.cs`
- *... and 54 more nodes in this community*

## Relationships

- [Equipment Catalog](Equipment_Catalog.md) (33 shared connections)
- [Dungeon Service Foe Invasion](Dungeon_Service_Foe_Invasion.md) (28 shared connections)
- [Equipment Service Recovery](Equipment_Service_Recovery.md) (18 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (17 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (15 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (14 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (14 shared connections)
- [Partner Catalog & Hero Destiny](Partner_Catalog_&_Hero_Destiny.md) (10 shared connections)
- [Growth Protocol Definitions](Growth_Protocol_Definitions.md) (6 shared connections)
- [Equipment Service History Scope](Equipment_Service_History_Scope.md) (6 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (6 shared connections)
- [God King & Arena Prestige State](God_King_&_Arena_Prestige_State.md) (6 shared connections)

## Source Files

- `src/LocalEdition.Server/EquipmentCatalog.cs`
- `src/LocalEdition.Server/EquipmentService.Growth.cs`
- `src/LocalEdition.Server/EquipmentService.History.cs`
- `src/LocalEdition.Server/EquipmentService.Late.cs`
- `src/LocalEdition.Server/EquipmentService.Recovery.cs`
- `src/LocalEdition.Server/EquipmentService.cs`

## Audit Trail

- EXTRACTED: 384 (85%)
- INFERRED: 66 (15%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*