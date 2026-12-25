# Divine Wing Service Lifecycle

> 18 nodes · cohesion 0.16

## Key Concepts

- **DivineWingService.ApplyLifecycle()** (19 connections) — `src/LocalEdition.Server/DivineWingService.Lifecycle.cs`
- **DivineWingService.PreviewLifecycle()** (12 connections) — `src/LocalEdition.Server/DivineWingService.Lifecycle.cs`
- **DivineWingService.Quote()** (11 connections) — `src/LocalEdition.Server/DivineWingService.Lifecycle.cs`
- **DivineWingService.Investment()** (9 connections) — `src/LocalEdition.Server/DivineWingService.cs`
- **DivineWingSourceCatalog.IsLegacyReceiptSources()** (6 connections) — `src/LocalEdition.Server/DivineWingSourceCatalog.cs`
- **DivineWingService.AddReward()** (5 connections) — `src/LocalEdition.Server/DivineWingService.Gems.cs`
- **DivineWingService.ValidatePreview()** (5 connections) — `src/LocalEdition.Server/DivineWingService.Lifecycle.cs`
- **DivineWingService.ConfirmLifecycle()** (5 connections) — `src/LocalEdition.Server/DivineWingService.cs`
- **DivineWingSourceCatalog.IsAcceptedReceiptSources()** (4 connections) — `src/LocalEdition.Server/DivineWingSourceCatalog.cs`
- **DivineWingPreview** (4 connections) — `src/LocalEdition.Server/DivineWingState.cs`
- **PreviewDivineWingLifecycleRequest** (3 connections)
- **RepeatedField** (3 connections)
- **DivineWingSourceCatalog.IsCurrentReceiptSources()** (3 connections) — `src/LocalEdition.Server/DivineWingSourceCatalog.cs`
- **ConfirmDivineWingLifecycleRequest** (2 connections)
- **ConfirmDivineWingLifecycleResponse** (2 connections)
- **DivineWingPreview.DivineWingPreview()** (2 connections) — `src/LocalEdition.Server/DivineWingState.cs`
- **DivineWingRewardSummary** (1 connections)
- **PreviewDivineWingLifecycleResponse** (1 connections)

## Relationships

- [Divine Wing Service History](Divine_Wing_Service_History.md) (18 shared connections)
- [Divine Wing Service](Divine_Wing_Service.md) (13 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (3 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (3 shared connections)
- [Divine Wing Source Catalog](Divine_Wing_Source_Catalog.md) (3 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (2 shared connections)
- [Divine Wing State](Divine_Wing_State.md) (2 shared connections)
- [Equipment Growth & Recovery History](Equipment_Growth_&_Recovery_History.md) (1 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (1 shared connections)
- [Divine Wing Service Growth](Divine_Wing_Service_Growth.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/DivineWingService.Gems.cs`
- `src/LocalEdition.Server/DivineWingService.Lifecycle.cs`
- `src/LocalEdition.Server/DivineWingService.cs`
- `src/LocalEdition.Server/DivineWingSourceCatalog.cs`
- `src/LocalEdition.Server/DivineWingState.cs`

## Audit Trail

- EXTRACTED: 67 (93%)
- INFERRED: 5 (7%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*