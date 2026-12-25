# Inventory Service Transactions

> 52 nodes · cohesion 0.10

## Key Concepts

- **InventoryService** (55 connections) — `src/LocalEdition.Server/InventoryService.Commerce.cs`
- **InventoryService.OpenRandom()** (32 connections) — `src/LocalEdition.Server/InventoryService.RandomBoxes.cs`
- **InventoryService.Mutate()** (31 connections) — `src/LocalEdition.Server/InventoryService.Transactions.cs`
- **InventoryService.Use()** (28 connections) — `src/LocalEdition.Server/InventoryService.cs`
- **ItemUseMutation** (27 connections)
- **ResourceMigration.ValidateOperationResources()** (20 connections) — `src/LocalEdition.Server/ResourceMigration.cs`
- **InventoryService.ExecuteHolidayBoxDirectUse()** (16 connections) — `src/LocalEdition.Server/InventoryService.cs`
- **InventoryService.Grant()** (15 connections) — `src/LocalEdition.Server/InventoryService.Transactions.cs`
- **InventoryService.OpenBox()** (14 connections) — `src/LocalEdition.Server/InventoryService.Transactions.cs`
- **InventoryService.Reject()** (13 connections) — `src/LocalEdition.Server/InventoryService.Transactions.cs`
- **InventoryService.ValidateOperationSource()** (13 connections) — `src/LocalEdition.Server/InventoryService.Transactions.cs`
- **InventoryService.ComposeEquipment()** (12 connections) — `src/LocalEdition.Server/InventoryService.Equipment.cs`
- **InventoryRewards.GrantEquipment()** (11 connections) — `src/LocalEdition.Server/InventoryRewards.cs`
- **InventoryService.Compose()** (11 connections) — `src/LocalEdition.Server/InventoryService.Commerce.cs`
- **RemainingInventoryCatalog.Encode()** (11 connections) — `src/LocalEdition.Server/RemainingInventoryCatalog.cs`
- **RandomBoxDrawAudit** (10 connections) — `src/LocalEdition.Server/InventoryService.RandomBoxes.cs`
- **InventoryService.PreviewCompose()** (9 connections) — `src/LocalEdition.Server/InventoryService.Commerce.cs`
- **InventoryService.RequireAccount()** (9 connections) — `src/LocalEdition.Server/InventoryService.Transactions.cs`
- **InventoryService.DebitItem()** (8 connections) — `src/LocalEdition.Server/InventoryService.Transactions.cs`
- **ClientGameCatalog** (7 connections)
- **InventoryService.SellFragments()** (7 connections) — `src/LocalEdition.Server/InventoryService.Commerce.cs`
- **InventoryService.Reconcile()** (7 connections) — `src/LocalEdition.Server/InventoryService.cs`
- **InventoryService.ReconcileInstances()** (7 connections) — `src/LocalEdition.Server/InventoryService.Transactions.cs`
- **ItemReward** (6 connections)
- **InventoryService.Available()** (6 connections) — `src/LocalEdition.Server/InventoryService.Commerce.cs`
- *... and 27 more nodes in this community*

## Relationships

- [Remaining Inventory Catalog](Remaining_Inventory_Catalog.md) (19 shared connections)
- [Drop Compliance Inventory Catalog](Drop_Compliance_Inventory_Catalog.md) (16 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (16 shared connections)
- [Festival Player Send Service](Festival_Player_Send_Service.md) (11 shared connections)
- [Lucky Draw Service & State](Lucky_Draw_Service_&_State.md) (11 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (10 shared connections)
- [Inventory & Six-Box Catalogs](Inventory_&_Six-Box_Catalogs.md) (9 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (8 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (8 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (7 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (5 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (5 shared connections)

## Source Files

- `src/LocalEdition.Server/InventoryRewards.cs`
- `src/LocalEdition.Server/InventoryService.Commerce.cs`
- `src/LocalEdition.Server/InventoryService.Equipment.cs`
- `src/LocalEdition.Server/InventoryService.Publication.cs`
- `src/LocalEdition.Server/InventoryService.RandomBoxes.cs`
- `src/LocalEdition.Server/InventoryService.Transactions.cs`
- `src/LocalEdition.Server/InventoryService.cs`
- `src/LocalEdition.Server/LuckyDrawState.cs`
- `src/LocalEdition.Server/RandomBoxCatalog.cs`
- `src/LocalEdition.Server/RemainingInventoryCatalog.cs`
- `src/LocalEdition.Server/ResourceMigration.cs`
- `src/LocalEdition.Server/ShopService.VipGift.cs`

## Audit Trail

- EXTRACTED: 293 (90%)
- INFERRED: 33 (10%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*