# Scoped Purchase Limits Core

> 16 nodes · cohesion 0.20

## Key Concepts

- **ScopedPurchaseLimitsWire** (8 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ValueSaleOffer** (8 connections)
- **ScopedPurchaseLimitsWire.TryReadResponseServerRemaining()** (6 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **PurchaseValueSaleOfferResponse** (6 connections)
- **ScopedPurchaseLimitsWire.WriteResponseServerRemaining()** (5 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseLimitsWire.WriteServerLimit()** (5 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseLimitsWire.ReadServerLimit()** (4 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseLimitsWire.EncodeVarintFields()** (3 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseLimitsWire.ReadOfferExtensionFields()** (3 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- **ScopedPurchaseLimitService.ReadServerLimit()** (3 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.TryReadResponseServerRemaining()** (3 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.WriteResponseServerRemaining()** (3 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.WriteServerLimit()** (3 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.ReadOfferExtensionFields()** (2 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitService.TryReadResponseServerRemaining()** (2 connections) — `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`
- **ScopedPurchaseLimitsWire.TryReadResponseServerRemaining()** (1 connections) — `client/quality-of-life/ScopedPurchaseLimitsCore.cs`

## Relationships

- [Scoped Purchase Limit Service](Scoped_Purchase_Limit_Service.md) (6 shared connections)
- [Festival Activity Service](Festival_Activity_Service.md) (3 shared connections)
- [Level Gift Service Exchange](Level_Gift_Service_Exchange.md) (2 shared connections)
- [Level Gift Exchange Catalog](Level_Gift_Exchange_Catalog.md) (2 shared connections)
- [Client-Server Wire Adapters](Client-Server_Wire_Adapters.md) (1 shared connections)
- [Six Box Dependency State](Six_Box_Dependency_State.md) (1 shared connections)

## Source Files

- `client/quality-of-life/ScopedPurchaseLimitsCore.cs`
- `src/LocalEdition.Server/ScopedPurchaseLimitService.cs`

## Audit Trail

- EXTRACTED: 40 (100%)
- INFERRED: 0 (0%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*