# Arena Service God King Settlement

> 6 nodes · cohesion 0.47

## Key Concepts

- **ArenaService.PollGodKingChange()** (9 connections) — `src/LocalEdition.Server/ArenaService.GodKingSettlement.cs`
- **GodKingChangedPush** (3 connections)
- **ArenaService.GodKingChange()** (3 connections) — `src/LocalEdition.Server/ArenaService.GodKingSettlement.cs`
- **GodKingPollPoint** (3 connections) — `src/LocalEdition.Server/ArenaService.GodKingSettlement.cs`
- **GodKingPollPoint** (2 connections)
- **GodKingPollPoint.GodKingPollPoint()** (2 connections) — `src/LocalEdition.Server/ArenaService.GodKingSettlement.cs`

## Relationships

- [Arena Ruler & Battle Service](Arena_Ruler_&_Battle_Service.md) (3 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (2 shared connections)
- [God King & Arena Prestige State](God_King_&_Arena_Prestige_State.md) (2 shared connections)
- [TCP Gateway Session & Workers](TCP_Gateway_Session_&_Workers.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/ArenaService.GodKingSettlement.cs`

## Audit Trail

- EXTRACTED: 12 (80%)
- INFERRED: 3 (20%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*