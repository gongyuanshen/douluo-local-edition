# Daily Dungeon Migration

> 7 nodes · cohesion 0.38

## Key Concepts

- **DailyDungeonMigration.Validate()** (7 connections) — `src/LocalEdition.Server/DailyDungeonMigration.cs`
- **DailyDungeonMigration** (6 connections) — `src/LocalEdition.Server/DailyDungeonMigration.cs`
- **DailyDungeonActivation** (5 connections) — `src/LocalEdition.Server/DailyDungeonMigration.cs`
- **DailyDungeonMigration.Sign()** (5 connections) — `src/LocalEdition.Server/DailyDungeonMigration.cs`
- **DailyDungeonActivation.DailyDungeonActivation()** (2 connections) — `src/LocalEdition.Server/DailyDungeonMigration.cs`
- **DailyDungeonMigration.Hex()** (2 connections) — `src/LocalEdition.Server/DailyDungeonMigration.cs`
- **DailyDungeonMigration.TryRun()** (2 connections) — `src/LocalEdition.Server/DailyDungeonMigration.cs`

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (5 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (3 shared connections)
- [Auth, Community & GroupDup Protocols](Auth,_Community_&_GroupDup_Protocols.md) (2 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (1 shared connections)
- [Daily Dungeon Service](Daily_Dungeon_Service.md) (1 shared connections)
- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/DailyDungeonMigration.cs`

## Audit Trail

- EXTRACTED: 21 (100%)
- INFERRED: 0 (0%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*