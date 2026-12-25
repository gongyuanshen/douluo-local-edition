# System Barrage Service

> 6 nodes · cohesion 0.47

## Key Concepts

- **AdminNoticeService.PollForPush()** (7 connections) — `src/LocalEdition.Server/AdminNoticeService.cs`
- **SystemBarrageDelivery** (5 connections) — `src/LocalEdition.Server/SystemBarrageService.cs`
- **SystemBarrageService.Poll()** (4 connections) — `src/LocalEdition.Server/SystemBarrageService.cs`
- **AdminNoticeService.Poll()** (3 connections) — `src/LocalEdition.Server/AdminNoticeService.cs`
- **SystemBarrageBatchPush** (3 connections)
- **SystemBarrageDelivery.SystemBarrageDelivery()** (2 connections) — `src/LocalEdition.Server/SystemBarrageService.cs`

## Relationships

- [Admin Notice Service](Admin_Notice_Service.md) (3 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (2 shared connections)
- [Login Announcement & Admin Notices](Login_Announcement_&_Admin_Notices.md) (1 shared connections)
- [TCP Gateway Session & Workers](TCP_Gateway_Session_&_Workers.md) (1 shared connections)
- [Battle Audit, Commit Events & Barrage](Battle_Audit,_Commit_Events_&_Barrage.md) (1 shared connections)
- [World Service & Handbook](World_Service_&_Handbook.md) (1 shared connections)
- [Festival Player Send Service](Festival_Player_Send_Service.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/AdminNoticeService.cs`
- `src/LocalEdition.Server/SystemBarrageService.cs`

## Audit Trail

- EXTRACTED: 15 (88%)
- INFERRED: 2 (12%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*