# Medal Shop Service

> 37 nodes · cohesion 0.12

## Key Concepts

- **MedalShopService** (36 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.Execute()** (27 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.BuildStateJson()** (20 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **LocalStore.ReadBusiness()** (14 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **MedalShopService.BuildResponse()** (12 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.GetView()** (11 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.ReadGlobalSnapshot()** (10 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.ResolveLimits()** (8 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopOfferRule** (7 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.ReadReceipt()** (7 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.BuildReplayedGrant()** (6 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopState** (6 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.ItemQuantity()** (5 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.PeriodKey()** (5 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.Reject()** (5 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.ValidateCommitted()** (5 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopReceipt** (4 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.FormatPurchaseLimitText()** (4 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.FormatScopedLimitsText()** (4 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.Remaining()** (4 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.BalanceOf()** (3 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.Hash()** (3 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.PeriodLabel()** (3 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.PersonalKey()** (3 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- **MedalShopService.ServerKey()** (3 connections) — `src/LocalEdition.Server/MedalShopService.cs`
- *... and 12 more nodes in this community*

## Relationships

- [Scoped Purchase Limit Service](Scoped_Purchase_Limit_Service.md) (10 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (6 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (5 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (5 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (5 shared connections)
- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (5 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (5 shared connections)
- [Growth Protocol Definitions](Growth_Protocol_Definitions.md) (4 shared connections)
- [Dungeon Service Foe Invasion](Dungeon_Service_Foe_Invasion.md) (4 shared connections)
- [TianMa Racing Service & Rules](TianMa_Racing_Service_&_Rules.md) (3 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (3 shared connections)
- [Dragon Treasure Service](Dragon_Treasure_Service.md) (2 shared connections)

## Source Files

- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/MedalShopService.cs`
- `src/LocalEdition.Server/WorldService.cs`

## Audit Trail

- EXTRACTED: 137 (88%)
- INFERRED: 19 (12%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*