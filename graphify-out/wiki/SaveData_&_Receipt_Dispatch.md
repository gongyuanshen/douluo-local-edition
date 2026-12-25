# SaveData & Receipt Dispatch

> 208 nodes · cohesion 0.01

## Key Concepts

- **OperationRecord** (925 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **FormationReceiptPolicy.Current()** (80 connections) — `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- **DungeonService.ValidateCoreOperation()** (10 connections) — `src/LocalEdition.Server/DungeonService.Core.cs`
- **TaskCatalog.ValidateOperationSource()** (7 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **TaskCatalog.IsCombatSource()** (6 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **TaskCatalog.IsMemorySource()** (6 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **TaskCatalog.IsMidasSource()** (6 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **DungeonService.ValidateDivineWingOperation()** (5 connections) — `src/LocalEdition.Server/DungeonService.DivineWing.cs`
- **DungeonService.ValidateDressOperation()** (5 connections) — `src/LocalEdition.Server/DungeonService.Dress.cs`
- **DungeonService.ValidateSoulWeaponOperation()** (5 connections) — `src/LocalEdition.Server/DungeonService.SoulWeapon.cs`
- **GuildResearchIncomeAudit** (5 connections) — `src/LocalEdition.Server/GuildResearchEffects.cs`
- **CrossServerHegemonyService.IsHomeReceipt()** (4 connections) — `src/LocalEdition.Server/CrossServerHegemonyService.cs`
- **ReceiptSequenceRow** (4 connections) — `src/LocalEdition.Server/ForbiddenService.Validation.cs`
- **FormationReceiptPolicy.V2()** (4 connections) — `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- **PeakArenaService.IsHomeReceipt()** (4 connections) — `src/LocalEdition.Server/PeakArenaService.cs`
- **SoulBoneRobService.IsPvpReceipt()** (4 connections) — `src/LocalEdition.Server/SoulBoneRobService.Pvp.cs`
- **TaskCatalog.IsArenaSource()** (4 connections) — `src/LocalEdition.Server/TaskCatalog.cs`
- **DragonTreasureService.IsReceipt()** (3 connections) — `src/LocalEdition.Server/DragonTreasureService.cs`
- **DragonTreasureService.IsRankReceipt()** (3 connections) — `src/LocalEdition.Server/DragonTreasureService.Rank.cs`
- **FormationReceiptPolicy.V3()** (3 connections) — `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- **GuildWarIncome.cs** (3 connections) — `src/LocalEdition.Server/GuildWarIncome.cs`
- **GuildWarIncomePrefix** (3 connections) — `src/LocalEdition.Server/GuildWarIncome.cs`
- **HeroAwakeningService.IsResetReceipt()** (3 connections) — `src/LocalEdition.Server/HeroAwakeningService.Reset.cs`
- **P3cMultiZoneHost.HomeReceiptNamespace()** (3 connections) — `src/LocalEdition.Server/P3cCrossWorldBridge.cs`
- **PartnerDisposalPreviewScope.Request()** (3 connections) — `src/LocalEdition.Server/PartnerRecoveryService.QuoteScope.cs`
- *... and 183 more nodes in this community*

## Relationships

- [Dungeon Service & Privilege Sweep](Dungeon_Service_&_Privilege_Sweep.md) (32 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (22 shared connections)
- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (20 shared connections)
- [Seven Day Rebate Spending](Seven_Day_Rebate_Spending.md) (19 shared connections)
- [TianMa Racing Service & Rules](TianMa_Racing_Service_&_Rules.md) (18 shared connections)
- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (16 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (16 shared connections)
- [Arena Ruler & Battle Service](Arena_Ruler_&_Battle_Service.md) (14 shared connections)
- [Claim Center Service](Claim_Center_Service.md) (14 shared connections)
- [Premium Roulette Service](Premium_Roulette_Service.md) (14 shared connections)
- [Equipment Growth & Recovery History](Equipment_Growth_&_Recovery_History.md) (14 shared connections)
- [Lucky Draw Service & State](Lucky_Draw_Service_&_State.md) (13 shared connections)

## Source Files

- `src/LocalEdition.Server/CrossServerHegemonyService.cs`
- `src/LocalEdition.Server/DragonTreasureService.Rank.cs`
- `src/LocalEdition.Server/DragonTreasureService.cs`
- `src/LocalEdition.Server/DungeonService.Core.cs`
- `src/LocalEdition.Server/DungeonService.DivineWing.cs`
- `src/LocalEdition.Server/DungeonService.Dress.cs`
- `src/LocalEdition.Server/DungeonService.SoulWeapon.cs`
- `src/LocalEdition.Server/ForbiddenService.Validation.cs`
- `src/LocalEdition.Server/FormationReceiptPolicy.cs`
- `src/LocalEdition.Server/GuildResearchEffects.cs`
- `src/LocalEdition.Server/GuildWarIncome.cs`
- `src/LocalEdition.Server/HeroAwakeningService.Reset.cs`
- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/LuckyCarnivalService.cs`
- `src/LocalEdition.Server/P3cCrossWorldBridge.cs`
- `src/LocalEdition.Server/PartnerRecoveryService.QuoteScope.cs`
- `src/LocalEdition.Server/PeakArenaService.cs`
- `src/LocalEdition.Server/PermanentDressSupplyCatalog.cs`
- `src/LocalEdition.Server/ShopService.VipGift.cs`
- `src/LocalEdition.Server/SignInAdvancedMigration.cs`

## Audit Trail

- EXTRACTED: 938 (87%)
- INFERRED: 140 (13%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*