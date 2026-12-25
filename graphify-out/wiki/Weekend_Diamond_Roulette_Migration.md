# Weekend Diamond Roulette Migration

> 21 nodes · cohesion 0.15

## Key Concepts

- **WeekendDiamondRouletteMigration.Apply()** (21 connections) — `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- **PremiumRouletteActivation** (11 connections) — `src/LocalEdition.Server/PremiumRouletteMigration.cs`
- **WeekendDiamondRouletteMigration.ValidateState()** (8 connections) — `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- **PremiumRouletteMigration.ValidateState()** (7 connections) — `src/LocalEdition.Server/PremiumRouletteMigration.cs`
- **WeekendDiamondRouletteMigration** (7 connections) — `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- **WeekendRouletteMigration.ValidateState()** (7 connections) — `src/LocalEdition.Server/WeekendRouletteMigration.cs`
- **PremiumRouletteMigration** (6 connections) — `src/LocalEdition.Server/PremiumRouletteMigration.cs`
- **MigrationClock** (6 connections) — `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- **WeekendRouletteMigration** (6 connections) — `src/LocalEdition.Server/WeekendRouletteMigration.cs`
- **PremiumRouletteActivation.PremiumRouletteActivation()** (5 connections) — `src/LocalEdition.Server/PremiumRouletteMigration.cs`
- **PremiumRouletteMigration.Sign()** (5 connections) — `src/LocalEdition.Server/PremiumRouletteMigration.cs`
- **WeekendDiamondRouletteMigration.Sign()** (5 connections) — `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- **WeekendRouletteMigration.Sign()** (5 connections) — `src/LocalEdition.Server/WeekendRouletteMigration.cs`
- **PremiumRouletteMigration.Hex()** (2 connections) — `src/LocalEdition.Server/PremiumRouletteMigration.cs`
- **PremiumRouletteMigration.TryRun()** (2 connections) — `src/LocalEdition.Server/PremiumRouletteMigration.cs`
- **MigrationClock.GetUtcNow()** (2 connections) — `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- **MigrationClock.MigrationClock()** (2 connections) — `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- **WeekendDiamondRouletteMigration.Hex()** (2 connections) — `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- **WeekendDiamondRouletteMigration.TryRun()** (2 connections) — `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- **WeekendRouletteMigration.Hex()** (2 connections) — `src/LocalEdition.Server/WeekendRouletteMigration.cs`
- **WeekendRouletteMigration.TryRun()** (2 connections) — `src/LocalEdition.Server/WeekendRouletteMigration.cs`

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (20 shared connections)
- [Banxia Retirement & Cross Migrations](Banxia_Retirement_&_Cross_Migrations.md) (8 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (7 shared connections)
- [Auth, Community & GroupDup Protocols](Auth,_Community_&_GroupDup_Protocols.md) (4 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (4 shared connections)
- [Premium Roulette Service](Premium_Roulette_Service.md) (4 shared connections)
- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (3 shared connections)
- [Save Management & Migration Loader](Save_Management_&_Migration_Loader.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/PremiumRouletteMigration.cs`
- `src/LocalEdition.Server/WeekendDiamondRouletteMigration.cs`
- `src/LocalEdition.Server/WeekendRouletteMigration.cs`

## Audit Trail

- EXTRACTED: 73 (88%)
- INFERRED: 10 (12%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*