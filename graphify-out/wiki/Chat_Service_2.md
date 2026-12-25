# Chat Service

> 21 nodes · cohesion 0.22

## Key Concepts

- **ChatService.History()** (19 connections) — `src/LocalEdition.Server/ChatService.cs`
- **ChatService.Reject()** (15 connections) — `src/LocalEdition.Server/ChatService.cs`
- **DragonTeamChatExpectation** (13 connections) — `src/LocalEdition.Server/DragonTeamChatProtocol.cs`
- **DragonTeamChatProtocol.Bind()** (13 connections) — `src/LocalEdition.Server/DragonTeamChatProtocol.cs`
- **ChatService.ValidateRequest()** (12 connections) — `src/LocalEdition.Server/ChatService.cs`
- **DragonTeamChatProtocol.Read()** (12 connections) — `src/LocalEdition.Server/DragonTeamChatProtocol.cs`
- **ChatService.ValidateHistoryRequest()** (10 connections) — `src/LocalEdition.Server/ChatService.cs`
- **ChatService.RequireMembership()** (9 connections) — `src/LocalEdition.Server/ChatService.cs`
- **DragonLegendService.ValidateTeamChatSendStatic()** (9 connections) — `src/LocalEdition.Server/CrossP3bSeams.cs`
- **ChatService.ValidateText()** (8 connections) — `src/LocalEdition.Server/ChatService.cs`
- **DragonLegendService.ValidateTeamChatHistoryStatic()** (8 connections) — `src/LocalEdition.Server/CrossP3bSeams.cs`
- **ChatService.GateGuildActivation()** (6 connections) — `src/LocalEdition.Server/ChatService.cs`
- **ChatService.Gate()** (5 connections) — `src/LocalEdition.Server/ChatService.cs`
- **DragonTeamChatProtocol** (5 connections) — `src/LocalEdition.Server/DragonTeamChatProtocol.cs`
- **GetChatHistoryRequest** (4 connections)
- **ChatService.Supported()** (4 connections) — `src/LocalEdition.Server/ChatService.cs`
- **DragonTeamChatProtocol.Invalid()** (4 connections) — `src/LocalEdition.Server/DragonTeamChatProtocol.cs`
- **DragonTeamChatProtocol.Payload()** (4 connections) — `src/LocalEdition.Server/DragonTeamChatProtocol.cs`
- **ChatChannel** (3 connections)
- **DragonTeamChatExpectation.DragonTeamChatExpectation()** (3 connections) — `src/LocalEdition.Server/DragonTeamChatProtocol.cs`
- **GetChatHistoryResponse** (2 connections)

## Relationships

- [Chat Service](Chat_Service.md) (31 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (11 shared connections)
- [Cross-Server Dragon Legend](Cross-Server_Dragon_Legend.md) (9 shared connections)
- [Guild Research & Dungeon Rewards](Guild_Research_&_Dungeon_Rewards.md) (9 shared connections)
- [Guild Core & Auto-Dissolve](Guild_Core_&_Auto-Dissolve.md) (2 shared connections)
- [Dragon Legend Rooms & Service](Dragon_Legend_Rooms_&_Service.md) (2 shared connections)
- [Activity, Boot & Treasure Protocols](Activity,_Boot_&_Treasure_Protocols.md) (2 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (1 shared connections)
- [Chat State](Chat_State.md) (1 shared connections)
- [Scoped Purchase Limit Service](Scoped_Purchase_Limit_Service.md) (1 shared connections)
- [LocalStore & Activity Receipt Index](LocalStore_&_Activity_Receipt_Index.md) (1 shared connections)
- [Horse Racing Phase 2 Service](Horse_Racing_Phase_2_Service.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/ChatService.cs`
- `src/LocalEdition.Server/CrossP3bSeams.cs`
- `src/LocalEdition.Server/DragonTeamChatProtocol.cs`

## Audit Trail

- EXTRACTED: 110 (91%)
- INFERRED: 11 (9%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*