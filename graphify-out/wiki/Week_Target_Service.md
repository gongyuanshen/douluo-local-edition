# Week Target Service

> 46 nodes · cohesion 0.09

## Key Concepts

- **WeekTargetService** (51 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.Execute()** (22 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.GetDetail()** (17 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.CollectZoneCandidates()** (14 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.SettleCrossNow()** (14 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.BuildFrozenDetailResponse()** (12 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.RefreshHome()** (12 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.SettleNow()** (12 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetAccountState** (10 connections) — `src/LocalEdition.Server/WeekTargetState.cs`
- **WeekTargetService.DeliverRankMailIdempotent()** (9 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.CreateMailVerifier()** (8 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetCatalog.Boxes()** (7 connections) — `src/LocalEdition.Server/WeekTargetCatalog.cs`
- **WeekTargetService.CollectLiveCandidates()** (7 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.RankCandidates()** (7 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.Reject()** (7 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.ValidateOperationSource()** (7 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.ValidateActionWire()** (6 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetCatalog.RankTiers()** (5 connections) — `src/LocalEdition.Server/WeekTargetCatalog.cs`
- **WeekTargetCatalog.Theme()** (5 connections) — `src/LocalEdition.Server/WeekTargetCatalog.cs`
- **WeekTargetService.CanonicalClaimRequest()** (5 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.IsBoxClaimed()** (5 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.NeedsLocalInitOrSettlement()** (5 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.SettleIfDue()** (5 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.ToProtoPlayer()** (5 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- **WeekTargetService.ValidateDetailWire()** (5 connections) — `src/LocalEdition.Server/WeekTargetService.cs`
- *... and 21 more nodes in this community*

## Relationships

- [Week Target State](Week_Target_State.md) (27 shared connections)
- [Week Target Catalog](Week_Target_Catalog.md) (10 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (10 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (8 shared connections)
- [Mail Service](Mail_Service.md) (7 shared connections)
- [Week Target Score Calculator](Week_Target_Score_Calculator.md) (6 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (5 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (4 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (4 shared connections)
- [World Service & Handbook](World_Service_&_Handbook.md) (3 shared connections)
- [Night Market Buff Service](Night_Market_Buff_Service.md) (3 shared connections)
- [Zone Registry](Zone_Registry.md) (3 shared connections)

## Source Files

- `src/LocalEdition.Server/MailService.cs`
- `src/LocalEdition.Server/WeekTargetCatalog.cs`
- `src/LocalEdition.Server/WeekTargetService.cs`
- `src/LocalEdition.Server/WeekTargetState.cs`

## Audit Trail

- EXTRACTED: 186 (83%)
- INFERRED: 37 (17%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*