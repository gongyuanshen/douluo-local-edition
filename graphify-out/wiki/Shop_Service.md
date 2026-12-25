# Shop Service

> 72 nodes · cohesion 0.06

## Key Concepts

- **ShopService** (79 connections) — `src/LocalEdition.Server/ResourceManagement.cs`
- **ShopService.Purchase()** (44 connections) — `src/LocalEdition.Server/ShopService.cs`
- **ShopService.ApplySourcePurchase()** (25 connections) — `src/LocalEdition.Server/ShopService.cs`
- **SoulCoreService.ReadShop()** (24 connections) — `src/LocalEdition.Server/SoulCoreService.ScoreShop.cs`
- **RecruitService.Settle()** (19 connections) — `src/LocalEdition.Server/RecruitService.cs`
- **PermanentDressSupplyCatalog** (18 connections) — `src/LocalEdition.Server/PermanentDressSupplyCatalog.cs`
- **RecruitService** (17 connections) — `src/LocalEdition.Server/RecruitService.cs`
- **ShopService.GetConfig()** (15 connections) — `src/LocalEdition.Server/ShopService.cs`
- **PurchaseShopItemRequest** (12 connections)
- **PermanentDressSupplyCatalog.ValidateOperation()** (12 connections) — `src/LocalEdition.Server/PermanentDressSupplyCatalog.cs`
- **ShopService.ProjectSourceConfig()** (12 connections) — `src/LocalEdition.Server/ShopService.cs`
- **SoulCoreService.ApplyScorePurchase()** (12 connections) — `src/LocalEdition.Server/SoulCoreService.ScoreShop.cs`
- **FestivalSendSupplyCatalog** (11 connections) — `src/LocalEdition.Server/FestivalSendSupplyCatalog.cs`
- **FestivalSendSupplyCatalog.ValidateOperation()** (11 connections) — `src/LocalEdition.Server/FestivalSendSupplyCatalog.cs`
- **ShopService.ValidateFestivalSendSupplySourceReceipts()** (11 connections) — `src/LocalEdition.Server/ShopService.FestivalSendSupply.cs`
- **ShopService.ValidateCosts()** (11 connections) — `src/LocalEdition.Server/ShopService.cs`
- **FestivalSendSupplyCatalog.ValidateHistory()** (10 connections) — `src/LocalEdition.Server/FestivalSendSupplyCatalog.cs`
- **ShopService.PrepareUnchangedProjection()** (10 connections) — `src/LocalEdition.Server/ShopService.cs`
- **ShopService.RequireRole()** (10 connections) — `src/LocalEdition.Server/ShopService.cs`
- **ShopService.ResetBusinessDay()** (10 connections) — `src/LocalEdition.Server/ShopService.cs`
- **ShopService.ValidateLuckyDrawSupplySourceReceipts()** (10 connections) — `src/LocalEdition.Server/ShopService.LuckyDrawSupply.cs`
- **PermanentDressSupplyCatalog.ValidateHistory()** (9 connections) — `src/LocalEdition.Server/PermanentDressSupplyCatalog.cs`
- **ShopService.DebitCosts()** (9 connections) — `src/LocalEdition.Server/ShopService.cs`
- **ShopService.Reconcile()** (8 connections) — `src/LocalEdition.Server/ShopService.cs`
- **ShopService.TryCaptureStableRead()** (8 connections) — `src/LocalEdition.Server/ShopService.cs`
- *... and 47 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (26 shared connections)
- [Soul Core State & Battle](Soul_Core_State_&_Battle.md) (24 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (24 shared connections)
- [Inventory & Six-Box Catalogs](Inventory_&_Six-Box_Catalogs.md) (15 shared connections)
- [God King Catalog](God_King_Catalog.md) (14 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (14 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (13 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (12 shared connections)
- [Lucky Draw Supply Catalog](Lucky_Draw_Supply_Catalog.md) (10 shared connections)
- [Arena Ruler & Battle Service](Arena_Ruler_&_Battle_Service.md) (9 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (9 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (8 shared connections)

## Source Files

- `src/LocalEdition.Server/AncientDragonShopCatalog.cs`
- `src/LocalEdition.Server/ArenaService.Purchase.cs`
- `src/LocalEdition.Server/FestivalSendSupplyCatalog.cs`
- `src/LocalEdition.Server/LuckyDrawSupplyCatalog.cs`
- `src/LocalEdition.Server/PermanentDressSupplyCatalog.cs`
- `src/LocalEdition.Server/RecruitService.cs`
- `src/LocalEdition.Server/ResourceManagement.cs`
- `src/LocalEdition.Server/ShopService.FestivalSendSupply.cs`
- `src/LocalEdition.Server/ShopService.LuckyDrawSupply.cs`
- `src/LocalEdition.Server/ShopService.PermanentDressSupply.cs`
- `src/LocalEdition.Server/ShopService.TemporaryVipSupply.cs`
- `src/LocalEdition.Server/ShopService.TimedDressSupply.cs`
- `src/LocalEdition.Server/ShopService.VipGift.cs`
- `src/LocalEdition.Server/ShopService.cs`
- `src/LocalEdition.Server/SoulCoreService.ScoreShop.cs`
- `src/LocalEdition.Server/SourceMineService.cs`
- `src/LocalEdition.Server/TemporaryVipSupplyCatalog.cs`
- `src/LocalEdition.Server/TimedDressSupplyCatalog.cs`

## Audit Trail

- EXTRACTED: 395 (91%)
- INFERRED: 39 (9%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*