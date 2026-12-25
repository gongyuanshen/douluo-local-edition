# Claim Center Service

> 74 nodes · cohesion 0.08

## Key Concepts

- **ClaimCenterService** (63 connections) — `src/LocalEdition.Server/ClaimCenterService.FieldFight.cs`
- **ClaimCenterService.Execute()** (33 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ClaimCenterService.ValidateOperation()** (20 connections) — `src/LocalEdition.Server/ClaimCenterService.Validation.cs`
- **ClaimCenterService.ValidateState()** (20 connections) — `src/LocalEdition.Server/ClaimCenterService.Validation.cs`
- **ClaimCenterService.ResolveClaimSource()** (16 connections) — `src/LocalEdition.Server/ClaimCenterService.FieldFight.cs`
- **ClaimCenterService.ApplyClaim()** (16 connections) — `src/LocalEdition.Server/ClaimCenterService.Vouchers.cs`
- **ClaimCenterEntry** (16 connections) — `src/LocalEdition.Server/ClaimCenterState.cs`
- **ClaimCenterService.Get()** (15 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ClaimCenterService.Reconstruct()** (15 connections) — `src/LocalEdition.Server/ClaimCenterService.Validation.cs`
- **CommunityClaimReward** (14 connections)
- **ClaimCenterService.Reward()** (14 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ClaimCenterService.AppendFieldFight()** (13 connections) — `src/LocalEdition.Server/ClaimCenterService.FieldFight.cs`
- **ClaimCenterService.Select()** (12 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ClaimCenterService.ApplyFieldFight()** (11 connections) — `src/LocalEdition.Server/ClaimCenterService.FieldFight.cs`
- **ClaimCenterService.Amounts()** (10 connections) — `src/LocalEdition.Server/ClaimCenterService.Vouchers.cs`
- **ClaimCenterService.Apply()** (9 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ClaimCenterService.IsReceipt()** (9 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ExecuteRedPacketActionResponse** (8 connections)
- **ClaimCenterService.ClaimResources()** (8 connections) — `src/LocalEdition.Server/ClaimCenterService.FieldFight.cs`
- **ClaimCenterService.IsClaimSource()** (8 connections) — `src/LocalEdition.Server/ClaimCenterService.FieldFight.cs`
- **ClaimCenterService.Append()** (8 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ClaimCenterService.Before()** (8 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ClaimCenterService.Reject()** (8 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ClaimCenterService.RequireClock()** (8 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- **ClaimCenterService.ValidateWire()** (8 connections) — `src/LocalEdition.Server/ClaimCenterService.cs`
- *... and 49 more nodes in this community*

## Relationships

- [Voucher Issue Service](Voucher_Issue_Service.md) (16 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (14 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (13 shared connections)
- [Field Fight Service & Settlement](Field_Fight_Service_&_Settlement.md) (12 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (12 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (10 shared connections)
- [Source Mine Service](Source_Mine_Service.md) (8 shared connections)
- [Cross Field Fight Service](Cross_Field_Fight_Service.md) (7 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (6 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (6 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (5 shared connections)
- [Auth, Community & GroupDup Protocols](Auth,_Community_&_GroupDup_Protocols.md) (4 shared connections)

## Source Files

- `src/LocalEdition.Server/ClaimCenterService.FieldFight.cs`
- `src/LocalEdition.Server/ClaimCenterService.Validation.cs`
- `src/LocalEdition.Server/ClaimCenterService.Vouchers.cs`
- `src/LocalEdition.Server/ClaimCenterService.cs`
- `src/LocalEdition.Server/ClaimCenterState.cs`
- `src/LocalEdition.Server/FieldFightState.cs`
- `src/LocalEdition.Server/VoucherClaimWire.cs`
- `src/LocalEdition.Server/VoucherIssueService.cs`
- `src/LocalEdition.Server/ZoneRegistry.cs`

## Audit Trail

- EXTRACTED: 340 (93%)
- INFERRED: 25 (7%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*