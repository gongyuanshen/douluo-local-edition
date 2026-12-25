# Temporary Vip Prefix Audit

> 15 nodes · cohesion 0.25

## Key Concepts

- **TemporaryVipService.ValidateState()** (26 connections) — `src/LocalEdition.Server/TemporaryVipService.cs`
- **TemporaryVipPrefixAudit** (21 connections) — `src/LocalEdition.Server/TemporaryVipPrefixAudit.cs`
- **Proof** (16 connections)
- **ActivityReceiptReadIndex.TemporaryVipPrefixes()** (6 connections) — `src/LocalEdition.Server/ActivityReceiptReadIndex.cs`
- **ActivityReceiptReadIndex.RecordTemporaryVipPrefixes()** (5 connections) — `src/LocalEdition.Server/ActivityReceiptReadIndex.cs`
- **TemporaryVipPrefixAudit.RememberSourceAudit()** (5 connections) — `src/LocalEdition.Server/TemporaryVipPrefixAudit.cs`
- **TemporaryVipPrefixAudit.SourceAuditProof()** (4 connections) — `src/LocalEdition.Server/TemporaryVipPrefixAudit.cs`
- **TemporaryVipService.ValidateSourceReceipts()** (4 connections) — `src/LocalEdition.Server/TemporaryVipService.cs`
- **TemporaryVipService.ValidateState()** (4 connections) — `src/LocalEdition.Server/TemporaryVipService.cs`
- **SourceProof** (3 connections) — `src/LocalEdition.Server/TemporaryVipPrefixAudit.cs`
- **TemporaryVipPrefixAudit.Verified()** (3 connections) — `src/LocalEdition.Server/TemporaryVipPrefixAudit.cs`
- **TemporaryVipPrefixAudit.Dispose()** (2 connections) — `src/LocalEdition.Server/TemporaryVipPrefixAudit.cs`
- **TemporaryVipPrefixAudit.TemporaryVipPrefixAudit()** (2 connections) — `src/LocalEdition.Server/TemporaryVipPrefixAudit.cs`
- **WindowsReceiptSha256.Dispose()** (2 connections) — `src/LocalEdition.Server/WindowsReceiptSha256.cs`
- **SourceProof** (1 connections)

## Relationships

- [Temporary Vip Service](Temporary_Vip_Service.md) (17 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (12 shared connections)
- [Windows Receipt Sha256](Windows_Receipt_Sha256.md) (4 shared connections)
- [Dragon Treasure Service Rank](Dragon_Treasure_Service_Rank.md) (3 shared connections)
- [Dungeon Service Foe Invasion](Dungeon_Service_Foe_Invasion.md) (3 shared connections)
- [Formation Receipt & Canonical Hash](Formation_Receipt_&_Canonical_Hash.md) (3 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (2 shared connections)
- [Soul Tool Service Paid History](Soul_Tool_Service_Paid_History.md) (1 shared connections)
- [Equipment Service History Scope](Equipment_Service_History_Scope.md) (1 shared connections)
- [Cross-Server Hegemony Service](Cross-Server_Hegemony_Service.md) (1 shared connections)
- [Divine Blessing](Divine_Blessing.md) (1 shared connections)
- [Record Hash Memo](Record_Hash_Memo.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/ActivityReceiptReadIndex.cs`
- `src/LocalEdition.Server/TemporaryVipPrefixAudit.cs`
- `src/LocalEdition.Server/TemporaryVipService.cs`
- `src/LocalEdition.Server/WindowsReceiptSha256.cs`

## Audit Trail

- EXTRACTED: 73 (94%)
- INFERRED: 5 (6%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*