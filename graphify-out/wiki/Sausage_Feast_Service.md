# Sausage Feast Service

> 41 nodes · cohesion 0.10

## Key Concepts

- **SausageFeastService** (30 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.Execute()** (22 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.GetDetail()** (13 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.ValidateOperation()** (11 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.Meals()** (10 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.RefreshHome()** (10 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.RequireDay()** (10 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **Source** (9 connections)
- **SausageFeastService.Reject()** (8 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.RequireActivation()** (8 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastActivation** (7 connections) — `src/LocalEdition.Server/SausageFeastMigration.cs`
- **SausageFeastService.History()** (7 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.Price()** (7 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **Meal** (5 connections)
- **SausageFeastClaim** (5 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.BusinessDay()** (5 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.Reward()** (5 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.Stamp()** (5 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.ValidateWire()** (5 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.Wallet()** (5 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **Day** (4 connections)
- **SausageFeastMigration.cs** (4 connections) — `src/LocalEdition.Server/SausageFeastMigration.cs`
- **SausageFeastMigration** (4 connections) — `src/LocalEdition.Server/SausageFeastMigration.cs`
- **SausageFeastService.IsReceipt()** (4 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- **SausageFeastService.LoadCatalog()** (4 connections) — `src/LocalEdition.Server/SausageFeastService.cs`
- *... and 16 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (21 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (7 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (5 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (5 shared connections)
- [Night Market Service & Buffs](Night_Market_Service_&_Buffs.md) (4 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (4 shared connections)
- [Night Market Buff Service](Night_Market_Buff_Service.md) (3 shared connections)
- [TianMa Racing Service & Rules](TianMa_Racing_Service_&_Rules.md) (3 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (2 shared connections)
- [Activity, Boot & Treasure Protocols](Activity,_Boot_&_Treasure_Protocols.md) (2 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (2 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (2 shared connections)

## Source Files

- `src/LocalEdition.Server/NightMarketBuffCatalog.cs`
- `src/LocalEdition.Server/NightMarketService.cs`
- `src/LocalEdition.Server/PrivilegeInvestmentCatalog.cs`
- `src/LocalEdition.Server/SausageFeastMigration.cs`
- `src/LocalEdition.Server/SausageFeastService.cs`

## Audit Trail

- EXTRACTED: 155 (96%)
- INFERRED: 6 (4%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*