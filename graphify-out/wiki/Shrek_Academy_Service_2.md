# Shrek Academy Service

> 18 nodes · cohesion 0.27

## Key Concepts

- **ShrekAcademyService.ExecuteActivateSenior()** (19 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ShrekAcademyService.ExecuteClaimLevel()** (16 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ShrekAcademyService.ExecuteShopBuy()** (15 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ShrekAcademyService.ApplyRewards()** (14 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ShrekAcademyService.ExecuteBuyLevel()** (14 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ShrekAcademyService.Reject()** (12 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ExecuteShrekAcademyActionRequest** (10 connections)
- **ShrekRewardItemRule** (10 connections) — `src/LocalEdition.Server/ShrekAcademyCatalog.cs`
- **ShrekAcademyService.ExecuteSelectGroup()** (7 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ShrekAcademyService.RequireCurrencyRow()** (7 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ShrekReward** (6 connections)
- **ShrekAcademyCatalog.ComputeLevel()** (6 connections) — `src/LocalEdition.Server/ShrekAcademyCatalog.cs`
- **ShrekAcademyCatalog.ToWireReward()** (6 connections) — `src/LocalEdition.Server/ShrekAcademyCatalog.cs`
- **ShrekAcademyService.ParseUintRuleOrSlot()** (5 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ShrekAcademyService.ValidateWire()** (5 connections) — `src/LocalEdition.Server/ShrekAcademyService.cs`
- **ShrekAcademyCatalog.GetLevelRewards()** (4 connections) — `src/LocalEdition.Server/ShrekAcademyCatalog.cs`
- **ShrekAcademyCatalog.ToWireReward()** (4 connections) — `src/LocalEdition.Server/ShrekAcademyCatalog.cs`
- **ShrekRewardItemRule.ShrekRewardItemRule()** (3 connections) — `src/LocalEdition.Server/ShrekAcademyCatalog.cs`

## Relationships

- [Shrek Academy Service](Shrek_Academy_Service.md) (22 shared connections)
- [Shrek Academy Catalog](Shrek_Academy_Catalog.md) (22 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (6 shared connections)
- [Shrek Academy State](Shrek_Academy_State.md) (6 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (5 shared connections)
- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (5 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (4 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (4 shared connections)
- [TianMa Racing Service & Rules](TianMa_Racing_Service_&_Rules.md) (2 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (1 shared connections)
- [Voucher Redemption Service Gifts](Voucher_Redemption_Service_Gifts.md) (1 shared connections)
- [Hidden Weapon Service](Hidden_Weapon_Service.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/ShrekAcademyCatalog.cs`
- `src/LocalEdition.Server/ShrekAcademyService.cs`

## Audit Trail

- EXTRACTED: 110 (90%)
- INFERRED: 12 (10%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*