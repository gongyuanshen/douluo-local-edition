# Chat Service

> 8 nodes · cohesion 0.32

## Key Concepts

- **ChatService.VisibleMessages()** (12 connections) — `src/LocalEdition.Server/ChatService.cs`
- **ChatService.RequireTeamMembership()** (8 connections) — `src/LocalEdition.Server/ChatService.cs`
- **DragonLegendService.TeamChatScope()** (6 connections) — `src/LocalEdition.Server/DragonLegendService.Rooms.cs`
- **ChatMessageRecord** (5 connections) — `src/LocalEdition.Server/ChatState.cs`
- **DragonLegendTeamChatScope** (5 connections) — `src/LocalEdition.Server/DragonLegendState.cs`
- **ChatService.VisiblePrivate()** (3 connections) — `src/LocalEdition.Server/ChatService.cs`
- **ChatMessageRecord.ChatMessageRecord()** (1 connections) — `src/LocalEdition.Server/ChatState.cs`
- **DragonLegendTeamChatScope.DragonLegendTeamChatScope()** (1 connections) — `src/LocalEdition.Server/DragonLegendState.cs`

## Relationships

- [Chat Service](Chat_Service.md) (12 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (3 shared connections)
- [Guild Core & Auto-Dissolve](Guild_Core_&_Auto-Dissolve.md) (2 shared connections)
- [Dragon Legend Rooms & Service](Dragon_Legend_Rooms_&_Service.md) (2 shared connections)
- [Hidden Weapon Service](Hidden_Weapon_Service.md) (1 shared connections)
- [Chat State](Chat_State.md) (1 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (1 shared connections)
- [Dragon Legend State](Dragon_Legend_State.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/ChatService.cs`
- `src/LocalEdition.Server/ChatState.cs`
- `src/LocalEdition.Server/DragonLegendService.Rooms.cs`
- `src/LocalEdition.Server/DragonLegendState.cs`

## Audit Trail

- EXTRACTED: 32 (100%)
- INFERRED: 0 (0%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*