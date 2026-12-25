# Dragon Treasure Service

> 35 nodes · cohesion 0.12

## Key Concepts

- **AcquisitionRewards** (98 connections) — `src/LocalEdition.Server/AcquisitionRewards.cs`
- **AcquisitionRewards.Grant()** (36 connections) — `src/LocalEdition.Server/AcquisitionRewards.cs`
- **DragonTreasureService.Execute()** (31 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureService.Reduce()** (31 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureService.ReduceRankClaim()** (24 connections) — `src/LocalEdition.Server/DragonTreasureService.Rank.cs`
- **DragonTreasureService.ClaimRank()** (23 connections) — `src/LocalEdition.Server/DragonTreasureService.Rank.cs`
- **DragonTreasureService.BuildState()** (15 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureAccountState** (15 connections) — `src/LocalEdition.Server/DragonTreasureState.cs`
- **DragonTreasureService.GetState()** (12 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureService.ResolveClaimableFlags()** (10 connections) — `src/LocalEdition.Server/DragonTreasureService.Rank.cs`
- **DragonTreasureCatalog.ResolveWindow()** (9 connections) — `src/LocalEdition.Server/DragonTreasureCatalog.cs`
- **DragonTreasureService.Reject()** (9 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureService.RequireRoleAccount()** (9 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureService.IsRankActivated()** (9 connections) — `src/LocalEdition.Server/DragonTreasureService.Rank.cs`
- **DragonTreasureWindow** (7 connections) — `src/LocalEdition.Server/DragonTreasureCatalog.cs`
- **DragonTreasureService.CurrencyBalance()** (7 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureService.HomeZoneId()** (7 connections) — `src/LocalEdition.Server/DragonTreasureService.Rank.cs`
- **DragonTreasureService.ItemQuantity()** (6 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureService.SerializeAccount()** (5 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureService.ReadExistingFrozenWindow()** (5 connections) — `src/LocalEdition.Server/DragonTreasureService.Rank.cs`
- **DragonTreasureArchivedWindow** (5 connections) — `src/LocalEdition.Server/DragonTreasureState.cs`
- **DragonTreasureService.CloneWindowState()** (4 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **ClaimDragonTreasureRankResponse** (2 connections)
- **ExecuteDragonTreasureResponse** (2 connections)
- **DragonTreasureWindow.DragonTreasureWindow()** (2 connections) — `src/LocalEdition.Server/DragonTreasureCatalog.cs`
- *... and 10 more nodes in this community*

## Relationships

- [Dragon Treasure Service Rank](Dragon_Treasure_Service_Rank.md) (28 shared connections)
- [Cross Foundation State](Cross_Foundation_State.md) (17 shared connections)
- [Dragon Treasure Catalog](Dragon_Treasure_Catalog.md) (13 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (12 shared connections)
- [Dragon Treasure State](Dragon_Treasure_State.md) (11 shared connections)
- [Inventory & Six-Box Catalogs](Inventory_&_Six-Box_Catalogs.md) (9 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (7 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (6 shared connections)
- [Dragon Treasure Protocol](Dragon_Treasure_Protocol.md) (5 shared connections)
- [Mail Service](Mail_Service.md) (4 shared connections)
- [Soul Core State & Battle](Soul_Core_State_&_Battle.md) (4 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (4 shared connections)

## Source Files

- `src/LocalEdition.Server/AcquisitionRewards.cs`
- `src/LocalEdition.Server/DragonTreasureCatalog.cs`
- `src/LocalEdition.Server/DragonTreasureService.Rank.cs`
- `src/LocalEdition.Server/DragonTreasureService.cs`
- `src/LocalEdition.Server/DragonTreasureState.cs`

## Audit Trail

- EXTRACTED: 234 (73%)
- INFERRED: 86 (27%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*