# Scoped Purchase Limit Service

> 44 nodes · cohesion 0.09

## Key Concepts

- **ResultCode** (102 connections)
- **ScopedPurchaseLimitService** (39 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.GetView()** (18 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitsCore** (12 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseLimitService.ReserveCrossGlobalIfNeeded()** (11 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLocalState** (9 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.CommitLocalGlobalIfSingleZone()** (8 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.ScopeKey()** (8 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitsCore.Remaining()** (7 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseGlobalState** (7 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.CommitLocalPersonalLimit()** (7 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.CommitLocalServerLimit()** (7 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitsCore.EffectiveRemaining()** (6 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseLimitsCore.FormatSummary()** (5 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseLimitsCore.PeriodKey()** (5 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedGlobalReservation** (5 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.ReadGlobalPurchased()** (5 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitsCore.FormatPurchaseSummary()** (4 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **DragonLegendShopQuote** (4 connections) — `src/LocalEdition.Server/DragonLegendShopCatalog.cs`
- **ScopedGlobalOpRecord** (4 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.ReadPersonalPurchased()** (4 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.ReadServerPurchased()** (4 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedLimits** (4 connections) — `src/LocalEdition.Server/WorldService.cs`
- **ScopedPurchaseLimitsCore.HasQuota()** (3 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseLimitsCore.PeriodLabel()** (3 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- *... and 19 more nodes in this community*

## Relationships

- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (14 shared connections)
- [Medal Shop Service](Medal_Shop_Service.md) (9 shared connections)
- [Festival Activity Service](Festival_Activity_Service.md) (7 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (7 shared connections)
- [Scoped Purchase Limits Core](Scoped_Purchase_Limits_Core.md) (6 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (5 shared connections)
- [Scoped Purchase Limit Service](Scoped_Purchase_Limit_Service.md) (3 shared connections)
- [Partner Development & Fengshen Reset](Partner_Development_&_Fengshen_Reset.md) (3 shared connections)
- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (3 shared connections)
- [World Service & Handbook](World_Service_&_Handbook.md) (3 shared connections)
- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (2 shared connections)
- [Dragon Legend Rooms & Service](Dragon_Legend_Rooms_&_Service.md) (2 shared connections)

## Source Files

- `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- `src/LocalEdition.Server/DragonLegendShopCatalog.cs`
- `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- `src/LocalEdition.Server/WorldService.cs`

## Audit Trail

- EXTRACTED: 228 (94%)
- INFERRED: 15 (6%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*