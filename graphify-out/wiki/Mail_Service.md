# Mail Service

> 50 nodes · cohesion 0.10

## Key Concepts

- **MailService** (41 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailSourceBatch** (28 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.Claim()** (22 connections) — `src/LocalEdition.Server/MailService.cs`
- **AcquisitionRewards.Reconcile()** (21 connections) — `src/LocalEdition.Server/AcquisitionRewards.cs`
- **MailService.ClaimAll()** (21 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.VerifyProtectedActivityMail()** (16 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.Reject()** (15 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.MapRewards()** (14 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.MarkRead()** (14 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.ValidateZeroPurchaseSourceReceipts()** (14 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.VerifySource()** (13 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.CommitClaim()** (12 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.Save()** (12 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.Grant()** (10 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.CaptureZeroPurchase()** (9 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.Find()** (8 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.ReadRole()** (8 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.SourceHash()** (8 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.Hash()** (7 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.RequireVisible()** (7 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.SelectClaimAll()** (7 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.CurrentMailboxDigest()** (6 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.ObserveMailboxChange()** (6 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.RequireReceipt()** (6 connections) — `src/LocalEdition.Server/MailService.cs`
- **MailService.ValidateZeroPurchaseOperation()** (6 connections) — `src/LocalEdition.Server/MailService.cs`
- *... and 25 more nodes in this community*

## Relationships

- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (15 shared connections)
- [Zero Purchase Service](Zero_Purchase_Service.md) (15 shared connections)
- [Mail Service](Mail_Service.md) (14 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (12 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (8 shared connections)
- [SaveData & Receipt Dispatch](SaveData_&_Receipt_Dispatch.md) (8 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (8 shared connections)
- [Dragon Treasure Service](Dragon_Treasure_Service.md) (4 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (4 shared connections)
- [Forbidden Land Actions & Shop](Forbidden_Land_Actions_&_Shop.md) (4 shared connections)
- [Soul Bone Rob PvP Service](Soul_Bone_Rob_PvP_Service.md) (4 shared connections)
- [Festival Player Send Service](Festival_Player_Send_Service.md) (4 shared connections)

## Source Files

- `src/LocalEdition.Server/AcquisitionRewards.cs`
- `src/LocalEdition.Server/MailService.cs`
- `src/LocalEdition.Server/ZeroPurchaseState.cs`

## Audit Trail

- EXTRACTED: 240 (88%)
- INFERRED: 32 (12%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*