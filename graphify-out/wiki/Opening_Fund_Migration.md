# Opening Fund Migration

> 7 nodes · cohesion 0.43

## Key Concepts

- **OpeningFundActivation** (9 connections) — `src/LocalEdition.Server/OpeningFundState.cs`
- **OpeningFundMigration.RequireCurrent()** (8 connections) — `src/LocalEdition.Server/OpeningFundMigration.cs`
- **OpeningFundMigration** (6 connections) — `src/LocalEdition.Server/OpeningFundMigration.cs`
- **OpeningFundMigration.ValidateActivation()** (6 connections) — `src/LocalEdition.Server/OpeningFundMigration.cs`
- **OpeningFundMigration.ValidateState()** (6 connections) — `src/LocalEdition.Server/OpeningFundMigration.cs`
- **OpeningFundMigration.TryRun()** (2 connections) — `src/LocalEdition.Server/OpeningFundMigration.cs`
- **OpeningFundActivation.OpeningFundActivation()** (2 connections) — `src/LocalEdition.Server/OpeningFundState.cs`

## Relationships

- [Opening Fund Service](Opening_Fund_Service.md) (7 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (4 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (4 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (3 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (2 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/OpeningFundMigration.cs`
- `src/LocalEdition.Server/OpeningFundState.cs`

## Audit Trail

- EXTRACTED: 26 (87%)
- INFERRED: 4 (13%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*