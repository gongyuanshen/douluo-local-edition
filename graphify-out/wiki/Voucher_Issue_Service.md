# Voucher Issue Service

> 30 nodes · cohesion 0.14

## Key Concepts

- **VoucherIssueService.Publish()** (18 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **CrossGroupDupService.WriteBattleMirror()** (17 connections) — `src/LocalEdition.Server/CrossGroupDupService.cs`
- **CrossOperationRecord** (16 connections) — `src/LocalEdition.Server/CrossFoundationState.cs`
- **VoucherIssueService** (15 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **VoucherIssueService.ValidateCrossBatches()** (12 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **VoucherIssueService.ReadIssue()** (11 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **CrossFoundationService.RecordHomeMirror()** (11 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **CrossHomeMirrorReceipt** (10 connections) — `src/LocalEdition.Server/CrossFoundationState.cs`
- **CrossFoundationService.MirrorOperationKey()** (10 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **VoucherIssueReceipt** (9 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **CrossFoundationService.RecordCrossFieldFightClaimMirror()** (9 connections) — `src/LocalEdition.Server/ZoneRegistry.cs`
- **VoucherClaimWire.Amount()** (7 connections) — `src/LocalEdition.Server/VoucherClaimWire.cs`
- **CrossHomeMirrorReceipt.CrossHomeMirrorReceipt()** (6 connections) — `src/LocalEdition.Server/CrossFoundationState.cs`
- **VoucherIssueService.BatchKey()** (6 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **VoucherIssueService.ReadReceipts()** (6 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **VoucherIssueService.ReceiptRecords()** (6 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **CrossFieldFightClaimFact** (5 connections) — `src/LocalEdition.Server/CrossFoundationState.cs`
- **GroupDupCrossSettlementReceipt** (5 connections) — `src/LocalEdition.Server/CrossP3bState.cs`
- **VoucherIssueService.BatchId()** (5 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **VoucherIssueService.IsIssueKey()** (5 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **VoucherIssueService.ReadBatch()** (5 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **VoucherIssueService.Receipts()** (4 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **VoucherIssueZone** (4 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **VoucherIssueService.DetachBatch()** (3 connections) — `src/LocalEdition.Server/VoucherIssueService.cs`
- **CrossFieldFightClaimFact.CrossFieldFightClaimFact()** (2 connections) — `src/LocalEdition.Server/CrossFoundationState.cs`
- *... and 5 more nodes in this community*

## Relationships

- [Claim Center Service](Claim_Center_Service.md) (16 shared connections)
- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (9 shared connections)
- [Cross P3b Migrations](Cross_P3b_Migrations.md) (6 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (5 shared connections)
- [Cross-World Store & Batch Journal](Cross-World_Store_&_Batch_Journal.md) (5 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (5 shared connections)
- [Cross P3b State](Cross_P3b_State.md) (4 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (4 shared connections)
- [Operator Mail Service](Operator_Mail_Service.md) (4 shared connections)
- [Checkpoint Maintenance & Backup Package](Checkpoint_Maintenance_&_Backup_Package.md) (3 shared connections)
- [Sea Trial Team State](Sea_Trial_Team_State.md) (3 shared connections)
- [Peak Arena & Cross-World Bridge](Peak_Arena_&_Cross-World_Bridge.md) (3 shared connections)

## Source Files

- `src/LocalEdition.Server/CrossFoundationState.cs`
- `src/LocalEdition.Server/CrossGroupDupService.cs`
- `src/LocalEdition.Server/CrossP3bState.cs`
- `src/LocalEdition.Server/VoucherClaimWire.cs`
- `src/LocalEdition.Server/VoucherIssueService.cs`
- `src/LocalEdition.Server/ZoneRegistry.cs`

## Audit Trail

- EXTRACTED: 133 (88%)
- INFERRED: 19 (12%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*