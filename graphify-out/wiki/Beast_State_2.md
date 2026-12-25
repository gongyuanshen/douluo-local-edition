# Beast State

> 18 nodes · cohesion 0.13

## Key Concepts

- **BeastInvasionState** (15 connections) — `src/LocalEdition.Server/BeastState.cs`
- **BeastService.DiscoverAt()** (14 connections) — `src/LocalEdition.Server/BeastService.cs`
- **BeastService.Discover()** (8 connections) — `src/LocalEdition.Server/BeastService.cs`
- **BeastService.InvasionBytes()** (7 connections) — `src/LocalEdition.Server/BeastService.Projection.cs`
- **BeastDiscoveryResult** (6 connections) — `src/LocalEdition.Server/BeastService.cs`
- **BeastService.InvasionView()** (5 connections) — `src/LocalEdition.Server/BeastService.Projection.cs`
- **BeastService.CurrentInvasion()** (3 connections) — `src/LocalEdition.Server/BeastService.cs`
- **BeastService.SweepInvasionBytes()** (3 connections) — `src/LocalEdition.Server/BeastService.PrivilegeSweep.cs`
- **BeastDiscoveryResult.BeastDiscoveryResult()** (1 connections) — `src/LocalEdition.Server/BeastService.cs`
- **CreatedAtMs** (1 connections) — `src/LocalEdition.Server/BeastState.cs`
- **CurrentHp** (1 connections) — `src/LocalEdition.Server/BeastState.cs`
- **DefinitionId** (1 connections) — `src/LocalEdition.Server/BeastState.cs`
- **ExpiresAtMs** (1 connections) — `src/LocalEdition.Server/BeastState.cs`
- **InvasionId** (1 connections) — `src/LocalEdition.Server/BeastState.cs`
- **LastAttackerAccountId** (1 connections) — `src/LocalEdition.Server/BeastState.cs`
- **MonsterLevel** (1 connections) — `src/LocalEdition.Server/BeastState.cs`
- **OwnerAccountId** (1 connections) — `src/LocalEdition.Server/BeastState.cs`
- **Shared** (1 connections) — `src/LocalEdition.Server/BeastState.cs`

## Relationships

- [Beast Service](Beast_Service.md) (8 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (6 shared connections)
- [Beast State](Beast_State.md) (3 shared connections)
- [Beast Catalog](Beast_Catalog.md) (3 shared connections)
- [Beast & WanFa Quick Entries](Beast_&_WanFa_Quick_Entries.md) (2 shared connections)
- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (2 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (2 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (2 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (2 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/BeastService.PrivilegeSweep.cs`
- `src/LocalEdition.Server/BeastService.Projection.cs`
- `src/LocalEdition.Server/BeastService.cs`
- `src/LocalEdition.Server/BeastState.cs`

## Audit Trail

- EXTRACTED: 44 (86%)
- INFERRED: 7 (14%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*