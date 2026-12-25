# Private Shop Protocol

> 10 nodes · cohesion 0.31

## Key Concepts

- **PrivateShopService.View()** (8 connections) — `src/LocalEdition.Server/PrivateShopService.cs`
- **PrivateShopProtocol** (7 connections) — `src/LocalEdition.Server/PrivateShopProtocol.cs`
- **PrivateShopProtocol.ExpectedRevision()** (5 connections) — `src/LocalEdition.Server/PrivateShopProtocol.cs`
- **PrivateShopProtocol.Append()** (4 connections) — `src/LocalEdition.Server/PrivateShopProtocol.cs`
- **PrivateShopProtocol.ShelfRevision()** (4 connections) — `src/LocalEdition.Server/PrivateShopProtocol.cs`
- **PrivateShopProtocol.WithRevision()** (4 connections) — `src/LocalEdition.Server/PrivateShopProtocol.cs`
- **PrivateShopService.Currency()** (4 connections) — `src/LocalEdition.Server/PrivateShopService.cs`
- **PurchaseTianqiShopItemRequest** (3 connections)
- **PrivateShopProtocol.WithExpectedRevision()** (3 connections) — `src/LocalEdition.Server/PrivateShopProtocol.cs`
- **TianqiShopState** (3 connections)

## Relationships

- [Private Shop Service](Private_Shop_Service.md) (7 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (3 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (2 shared connections)
- [Activity, Boot & Treasure Protocols](Activity,_Boot_&_Treasure_Protocols.md) (1 shared connections)
- [World Publication Policy](World_Publication_Policy.md) (1 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (1 shared connections)
- [Private Shop Catalog](Private_Shop_Catalog.md) (1 shared connections)
- [Private Shop State](Private_Shop_State.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/PrivateShopProtocol.cs`
- `src/LocalEdition.Server/PrivateShopService.cs`

## Audit Trail

- EXTRACTED: 31 (100%)
- INFERRED: 0 (0%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*