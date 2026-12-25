# Soul Bone Rob Wire Schema

> 12 nodes · cohesion 0.27

## Key Concepts

- **SoulBoneRobWireSchema** (10 connections) — `src/LocalEdition.Server/SoulBoneRobWireSchema.cs`
- **MailboxProjection.EncodePushChunks()** (8 connections) — `src/LocalEdition.Server/MailboxProjection.cs`
- **SoulBoneRobWireSchema.EncodeMailboxChangedPush()** (6 connections) — `src/LocalEdition.Server/SoulBoneRobWireSchema.cs`
- **SoulBoneRobWireSchema.StampOpponent()** (5 connections) — `src/LocalEdition.Server/SoulBoneRobWireSchema.cs`
- **SoulBoneRobWireSchema.StripFields()** (5 connections) — `src/LocalEdition.Server/SoulBoneRobWireSchema.cs`
- **ItemStack** (4 connections)
- **SoulBoneRobService.CurrentSoulBoneFragmentStacks()** (4 connections) — `src/LocalEdition.Server/SoulBoneRobService.Pvp.cs`
- **SoulBoneRobWireSchema.StampPvpBattleResult()** (4 connections) — `src/LocalEdition.Server/SoulBoneRobWireSchema.cs`
- **SoulBoneRobWireSchema.StampRequestTargetPlayer()** (3 connections) — `src/LocalEdition.Server/SoulBoneRobWireSchema.cs`
- **SoulBoneRobOpponent** (2 connections)
- **SoulBoneRobWireSchema.ReadMailboxPushFragmentStacks()** (2 connections) — `src/LocalEdition.Server/SoulBoneRobWireSchema.cs`
- **SoulBoneRobWireSchema.TryReadOpponent()** (2 connections) — `src/LocalEdition.Server/SoulBoneRobWireSchema.cs`

## Relationships

- [Soul Bone Rob PvP Service](Soul_Bone_Rob_PvP_Service.md) (7 shared connections)
- [Mailbox Wire](Mailbox_Wire.md) (5 shared connections)
- [God King & Arena Prestige State](God_King_&_Arena_Prestige_State.md) (4 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (1 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (1 shared connections)
- [Server Catalog & Wire Schemas](Server_Catalog_&_Wire_Schemas.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/MailboxProjection.cs`
- `src/LocalEdition.Server/SoulBoneRobService.Pvp.cs`
- `src/LocalEdition.Server/SoulBoneRobWireSchema.cs`

## Audit Trail

- EXTRACTED: 37 (100%)
- INFERRED: 0 (0%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*