# Dungeon Service & Privilege Sweep

> 186 nodes · cohesion 0.03

## Key Concepts

- **DungeonService** (169 connections) — `src/LocalEdition.Server/DungeonService.Core.cs`
- **DungeonService.StartBattle()** (74 connections) — `src/LocalEdition.Server/DungeonService.cs`
- **DungeonCatalog** (62 connections) — `src/LocalEdition.Server/DungeonCatalog.cs`
- **DungeonService.ReducePrivilegeSweep()** (48 connections) — `src/LocalEdition.Server/DungeonService.PrivilegeSweep.cs`
- **DungeonService.AdvanceSweep()** (43 connections) — `src/LocalEdition.Server/DungeonService.Transactions.cs`
- **ResourceRecovery.AfterMutation()** (42 connections) — `src/LocalEdition.Server/ResourceRecovery.cs`
- **DungeonService.StartFoeBattle()** (36 connections) — `src/LocalEdition.Server/DungeonService.FoeBattle.cs`
- **DungeonService.ValidateMemorySourceReceipts()** (36 connections) — `src/LocalEdition.Server/DungeonService.Memory.cs`
- **TitleEffects.Capture()** (29 connections) — `src/LocalEdition.Server/TitleEffects.cs`
- **DailyTaskService.Record()** (25 connections) — `src/LocalEdition.Server/DailyTaskService.cs`
- **DungeonService.AdvancePrivilegeSweep()** (25 connections) — `src/LocalEdition.Server/DungeonService.PrivilegeSweep.cs`
- **DungeonService.ReadRole()** (23 connections) — `src/LocalEdition.Server/DungeonService.cs`
- **DungeonService.ClaimBox()** (21 connections) — `src/LocalEdition.Server/DungeonService.Transactions.cs`
- **PlayerProgression.AddExperience()** (21 connections) — `src/LocalEdition.Server/PlayerProgression.cs`
- **DungeonService.GetChapterView()** (20 connections) — `src/LocalEdition.Server/DungeonService.cs`
- **NormalDropAudit** (20 connections) — `src/LocalEdition.Server/NormalDropCatalog.cs`
- **DungeonService.ReadTransaction()** (19 connections) — `src/LocalEdition.Server/DungeonService.Transactions.cs`
- **DungeonService.SaveTransaction()** (19 connections) — `src/LocalEdition.Server/DungeonService.Transactions.cs`
- **DungeonService.PurchaseAttempts()** (18 connections) — `src/LocalEdition.Server/DungeonService.Transactions.cs`
- **DungeonService.ValidatePrivilegeSweepSource()** (16 connections) — `src/LocalEdition.Server/DungeonService.PrivilegeSweep.cs`
- **DungeonService.SweepReceipt()** (16 connections) — `src/LocalEdition.Server/DungeonService.SweepReceipts.cs`
- **DungeonService.CurrentChapter()** (15 connections) — `src/LocalEdition.Server/DungeonService.cs`
- **DungeonService.ValidatePrivilegeSweepOperation()** (15 connections) — `src/LocalEdition.Server/DungeonService.PrivilegeSweep.cs`
- **DungeonService.ApplyBoxRewards()** (15 connections) — `src/LocalEdition.Server/DungeonService.Transactions.cs`
- **FestivalActivityService.RefreshHome()** (14 connections) — `src/LocalEdition.Server/FestivalActivityService.cs`
- *... and 161 more nodes in this community*

## Relationships

- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (67 shared connections)
- [Dungeon Battle Simulation](Dungeon_Battle_Simulation.md) (35 shared connections)
- [Elite Dungeon Catalog](Elite_Dungeon_Catalog.md) (33 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (32 shared connections)
- [Soul Bone Rob PvP Service](Soul_Bone_Rob_PvP_Service.md) (30 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (22 shared connections)
- [Sea Trial Service](Sea_Trial_Service.md) (21 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (19 shared connections)
- [Daily Dungeon Service](Daily_Dungeon_Service.md) (17 shared connections)
- [Beast Discovery & Daily Dungeon](Beast_Discovery_&_Daily_Dungeon.md) (17 shared connections)
- [Memory Dungeon Catalog](Memory_Dungeon_Catalog.md) (15 shared connections)
- [Arena Ruler & Battle Service](Arena_Ruler_&_Battle_Service.md) (15 shared connections)

## Source Files

- `src/LocalEdition.Server/BeastDiscoveryEvidence.cs`
- `src/LocalEdition.Server/DailyTaskService.cs`
- `src/LocalEdition.Server/DungeonCatalog.cs`
- `src/LocalEdition.Server/DungeonService.Core.cs`
- `src/LocalEdition.Server/DungeonService.DivineWing.cs`
- `src/LocalEdition.Server/DungeonService.Dress.cs`
- `src/LocalEdition.Server/DungeonService.FoeBattle.cs`
- `src/LocalEdition.Server/DungeonService.FoeInvasion.cs`
- `src/LocalEdition.Server/DungeonService.LevelGiftExchange.cs`
- `src/LocalEdition.Server/DungeonService.MaterialDrops.cs`
- `src/LocalEdition.Server/DungeonService.Memory.cs`
- `src/LocalEdition.Server/DungeonService.PrivilegePlans.cs`
- `src/LocalEdition.Server/DungeonService.PrivilegeSweep.cs`
- `src/LocalEdition.Server/DungeonService.SoulWeapon.cs`
- `src/LocalEdition.Server/DungeonService.SweepReceipts.cs`
- `src/LocalEdition.Server/DungeonService.Transactions.cs`
- `src/LocalEdition.Server/DungeonService.cs`
- `src/LocalEdition.Server/EliteChapterExtension.cs`
- `src/LocalEdition.Server/EliteDungeonCatalog.cs`
- `src/LocalEdition.Server/FestivalActivityService.cs`

## Audit Trail

- EXTRACTED: 986 (85%)
- INFERRED: 176 (15%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*