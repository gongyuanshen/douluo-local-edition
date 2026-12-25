# TianMa Racing Service & Rules

> 82 nodes · cohesion 0.08

## Key Concepts

- **ReadOnlySpan** (120 connections)
- **TianMaRacingService** (72 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **LocalStore.RegisterFinalReceipt()** (59 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **TianMaRacingService.ExecuteCheer()** (35 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.ExecuteChat()** (31 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.ExecuteBet()** (30 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.ProjectState()** (24 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingWindow** (19 connections) — `src/LocalEdition.Server/TianMaRacingRules.cs`
- **TianMaRacingService.ValidateSourceReceipts()** (19 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.GetView()** (16 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.PollPush()** (14 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.Reject()** (14 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.CheckClock()** (13 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.Track()** (13 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.ValidateBetOperation()** (13 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.ValidateExtraOperation()** (13 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.ValidateSettleEventOperation()** (13 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.Extras()** (12 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **CurrencyBalance** (11 connections)
- **TianMaRacingService.Due()** (11 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **TianMaRacingService.ObserveCursor()** (11 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- **HorseRacingTrack** (10 connections) — `src/LocalEdition.Server/HorseRacingRules.cs`
- **TianMaRacingRules** (10 connections) — `src/LocalEdition.Server/TianMaRacingRules.cs`
- **TianMaRacingRules.ViewWindow()** (10 connections) — `src/LocalEdition.Server/TianMaRacingRules.cs`
- **TianMaRacingService.Bets()** (10 connections) — `src/LocalEdition.Server/TianMaRacingService.cs`
- *... and 57 more nodes in this community*

## Relationships

- [Tian Ma Racing State](Tian_Ma_Racing_State.md) (28 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (25 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (19 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (18 shared connections)
- [Horse Racing Phase 2 Service](Horse_Racing_Phase_2_Service.md) (15 shared connections)
- [Wonderland Checkpoint Service](Wonderland_Checkpoint_Service.md) (14 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (14 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (12 shared connections)
- [Save Checkpoint & History Storage](Save_Checkpoint_&_History_Storage.md) (9 shared connections)
- [Horse Racing Phase2 Catalog](Horse_Racing_Phase2_Catalog.md) (8 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (7 shared connections)
- [Hidden Weapon Service](Hidden_Weapon_Service.md) (7 shared connections)

## Source Files

- `src/LocalEdition.Server/HorseRacingRules.cs`
- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/TianMaRacingRules.cs`
- `src/LocalEdition.Server/TianMaRacingService.cs`
- `src/LocalEdition.Server/TianMaRacingState.cs`

## Audit Trail

- EXTRACTED: 540 (86%)
- INFERRED: 85 (14%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*