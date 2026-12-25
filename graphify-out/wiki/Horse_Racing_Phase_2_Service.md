# Horse Racing Phase 2 Service

> 76 nodes · cohesion 0.08

## Key Concepts

- **HorseRacingService** (64 connections) — `src/LocalEdition.Server/HorseRacingService.Phase2.cs`
- **HorseRacingService.Execute()** (29 connections) — `src/LocalEdition.Server/HorseRacingService.cs`
- **HorseRacingService.ExecuteExtra()** (29 connections) — `src/LocalEdition.Server/HorseRacingService.Phase2.cs`
- **HorseRacingWindow** (22 connections) — `src/LocalEdition.Server/HorseRacingRules.cs`
- **HorseRacingService.Project()** (22 connections) — `src/LocalEdition.Server/HorseRacingService.cs`
- **HorseRacingService.ValidatePhase2Receipts()** (16 connections) — `src/LocalEdition.Server/HorseRacingService.Phase2.cs`
- **HorseRacingService.RequireActive()** (15 connections) — `src/LocalEdition.Server/HorseRacingService.cs`
- **ExtraAction** (14 connections)
- **HorseRacingService.PollPush()** (14 connections) — `src/LocalEdition.Server/HorseRacingService.cs`
- **HorseRacingService.Track()** (14 connections) — `src/LocalEdition.Server/HorseRacingService.Phase2.cs`
- **HorseRacingService.GetHistory()** (13 connections) — `src/LocalEdition.Server/HorseRacingService.cs`
- **HorseRacingService.ValidateBet()** (13 connections) — `src/LocalEdition.Server/HorseRacingService.Settlement.cs`
- **HorseRacingService.ValidateSourceReceipts()** (13 connections) — `src/LocalEdition.Server/HorseRacingService.Settlement.cs`
- **HorseRacingService.GetState()** (12 connections) — `src/LocalEdition.Server/HorseRacingService.cs`
- **HorseRacingService.Extras()** (12 connections) — `src/LocalEdition.Server/HorseRacingService.Phase2.cs`
- **HorseRacingService.ObserveCursor()** (11 connections) — `src/LocalEdition.Server/HorseRacingService.cs`
- **HorseRacingService.StateMeta()** (11 connections) — `src/LocalEdition.Server/HorseRacingService.cs`
- **HorseRacingService.Bets()** (11 connections) — `src/LocalEdition.Server/HorseRacingService.Settlement.cs`
- **HorseRacingService.Due()** (11 connections) — `src/LocalEdition.Server/HorseRacingService.Settlement.cs`
- **HorseRacingService.SettleDue()** (11 connections) — `src/LocalEdition.Server/HorseRacingService.Settlement.cs`
- **HorseRacingRules.ViewWindow()** (10 connections) — `src/LocalEdition.Server/HorseRacingRules.cs`
- **HorseRacingService.Reject()** (10 connections) — `src/LocalEdition.Server/HorseRacingService.cs`
- **HorseRacingService.CheckItem()** (10 connections) — `src/LocalEdition.Server/HorseRacingService.Phase2.cs`
- **ExecuteHorseRacingActionRequest** (9 connections)
- **HorseRacingService.CheckMessage()** (9 connections) — `src/LocalEdition.Server/HorseRacingService.Phase2.cs`
- *... and 51 more nodes in this community*

## Relationships

- [Domain Data Migrations](Domain_Data_Migrations.md) (25 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (17 shared connections)
- [Horse Racing State](Horse_Racing_State.md) (16 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (16 shared connections)
- [TianMa Racing Service & Rules](TianMa_Racing_Service_&_Rules.md) (15 shared connections)
- [Horse Racing Rules](Horse_Racing_Rules.md) (15 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (11 shared connections)
- [Horse Racing Wire](Horse_Racing_Wire.md) (8 shared connections)
- [Horse Racing Phase2 Catalog](Horse_Racing_Phase2_Catalog.md) (6 shared connections)
- [Hidden Weapon Service](Hidden_Weapon_Service.md) (6 shared connections)
- [Auth, Community & GroupDup Protocols](Auth,_Community_&_GroupDup_Protocols.md) (5 shared connections)
- [Mail Service](Mail_Service.md) (5 shared connections)

## Source Files

- `client/quality-of-life/HorseRacingWire.cs`
- `src/LocalEdition.Server/HorseRacingPhase2State.cs`
- `src/LocalEdition.Server/HorseRacingRules.cs`
- `src/LocalEdition.Server/HorseRacingService.Phase2.cs`
- `src/LocalEdition.Server/HorseRacingService.Settlement.cs`
- `src/LocalEdition.Server/HorseRacingService.cs`
- `src/LocalEdition.Server/HorseRacingState.cs`

## Audit Trail

- EXTRACTED: 373 (93%)
- INFERRED: 27 (7%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*