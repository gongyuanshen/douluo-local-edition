# Level Gift Service Exchange

> 45 nodes · cohesion 0.10

## Key Concepts

- **LevelGiftService** (33 connections) — `src/LocalEdition.Server/LevelGiftService.Diamond.cs`
- **ExecuteActivityActionResponse** (28 connections)
- **LevelGiftService.ExecuteExchange()** (20 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftService.Execute()** (16 connections) — `src/LocalEdition.Server/LevelGiftService.cs`
- **LevelGiftService.ExecuteDiamond()** (12 connections) — `src/LocalEdition.Server/LevelGiftService.Diamond.cs`
- **LevelGiftService.ProjectExchange()** (11 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftExchangeGrantInput** (10 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftService.GrantExchange()** (10 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftService.GetDetail()** (10 connections) — `src/LocalEdition.Server/LevelGiftService.cs`
- **LevelGiftService.Reject()** (10 connections) — `src/LocalEdition.Server/LevelGiftService.cs`
- **LevelGiftService.RequireAccount()** (10 connections) — `src/LocalEdition.Server/LevelGiftService.cs`
- **LevelGiftService.GrantDiamond()** (9 connections) — `src/LocalEdition.Server/LevelGiftService.Diamond.cs`
- **LevelGiftService.RefreshHome()** (9 connections) — `src/LocalEdition.Server/LevelGiftService.cs`
- **LevelGiftService.ValidateDiamondSourceReceipts()** (8 connections) — `src/LocalEdition.Server/LevelGiftService.Diamond.cs`
- **LevelGiftService.ValidateExchangeSourceReceipts()** (8 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftService.ValidateDiamondOperation()** (7 connections) — `src/LocalEdition.Server/LevelGiftService.Diamond.cs`
- **LevelGiftService.SetExchangeView()** (7 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftExchangeProjection** (6 connections) — `src/LocalEdition.Server/LevelGiftExchangeProtocol.cs`
- **LevelGiftExchangeProtocol** (6 connections) — `src/LocalEdition.Server/LevelGiftExchangeProtocol.cs`
- **LevelGiftService.IsDiamondReceipt()** (6 connections) — `src/LocalEdition.Server/LevelGiftService.Diamond.cs`
- **LevelGiftExchangePurchase** (6 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftService.Purchases()** (6 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftService.SoulBoneHash()** (6 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftService.ValidateExchangeOperation()** (6 connections) — `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- **LevelGiftTier** (5 connections)
- *... and 20 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (12 shared connections)
- [Activity, Boot & Treasure Protocols](Activity,_Boot_&_Treasure_Protocols.md) (10 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (10 shared connections)
- [Night Market Buff Service](Night_Market_Buff_Service.md) (9 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (8 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (6 shared connections)
- [Voucher Campaign Rules](Voucher_Campaign_Rules.md) (5 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (5 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (5 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (4 shared connections)
- [Level Gift Exchange Catalog](Level_Gift_Exchange_Catalog.md) (4 shared connections)
- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (4 shared connections)

## Source Files

- `src/LocalEdition.Server/LevelGiftDiamondProtocol.cs`
- `src/LocalEdition.Server/LevelGiftExchangeProtocol.cs`
- `src/LocalEdition.Server/LevelGiftService.Diamond.cs`
- `src/LocalEdition.Server/LevelGiftService.Exchange.cs`
- `src/LocalEdition.Server/LevelGiftService.cs`
- `src/LocalEdition.Server/NightMarketService.cs`
- `src/LocalEdition.Server/NightMarketVoucherService.cs`

## Audit Trail

- EXTRACTED: 221 (94%)
- INFERRED: 13 (6%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*