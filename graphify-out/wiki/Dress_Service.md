# Dress Service

> 18 nodes · cohesion 0.25

## Key Concepts

- **DressService.Apply()** (19 connections) — `src/LocalEdition.Server/DressService.cs`
- **DressService.Reject()** (17 connections) — `src/LocalEdition.Server/DressService.cs`
- **DressService.Domain()** (15 connections) — `src/LocalEdition.Server/DressService.cs`
- **DressService.Reset()** (14 connections) — `src/LocalEdition.Server/DressService.Reset.cs`
- **DressService.ActivateTimed()** (11 connections) — `src/LocalEdition.Server/DressService.TimedDress.cs`
- **OperateDressRequest** (9 connections)
- **DressService.Pay()** (8 connections) — `src/LocalEdition.Server/DressService.cs`
- **DressService.ResetTarget()** (8 connections) — `src/LocalEdition.Server/DressService.TimedDressPublication.cs`
- **DressService.Owned()** (7 connections) — `src/LocalEdition.Server/DressService.cs`
- **TimedDressProtocol.ReadRequest()** (7 connections) — `src/LocalEdition.Server/TimedDressProtocol.cs`
- **DressService.Add()** (6 connections) — `src/LocalEdition.Server/DressService.cs`
- **DressService.PayCultivation()** (6 connections) — `src/LocalEdition.Server/DressService.cs`
- **DressService.ValidateRequest()** (5 connections) — `src/LocalEdition.Server/DressService.History.cs`
- **TimedDressRequest** (4 connections) — `src/LocalEdition.Server/TimedDressProtocol.cs`
- **DressService.CurrencyId()** (3 connections) — `src/LocalEdition.Server/DressService.cs`
- **TimedDressProtocol** (3 connections) — `src/LocalEdition.Server/TimedDressProtocol.cs`
- **TimedDressProtocol.Select()** (3 connections) — `src/LocalEdition.Server/TimedDressProtocol.cs`
- **TimedDressRequest.TimedDressRequest()** (1 connections) — `src/LocalEdition.Server/TimedDressProtocol.cs`

## Relationships

- [Dress Service History](Dress_Service_History.md) (28 shared connections)
- [Dress Service](Dress_Service.md) (10 shared connections)
- [Soul Weapon Service & Mirror](Soul_Weapon_Service_&_Mirror.md) (9 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (5 shared connections)
- [Dress Service Strengthen All](Dress_Service_Strengthen_All.md) (4 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (3 shared connections)
- [Dress Source Catalog](Dress_Source_Catalog.md) (2 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (2 shared connections)
- [Growth Protocol Definitions](Growth_Protocol_Definitions.md) (2 shared connections)
- [Timed Dress Sync Protocol](Timed_Dress_Sync_Protocol.md) (1 shared connections)
- [Scoped Purchase Limit Service](Scoped_Purchase_Limit_Service.md) (1 shared connections)
- [Dress State](Dress_State.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/DressService.History.cs`
- `src/LocalEdition.Server/DressService.Reset.cs`
- `src/LocalEdition.Server/DressService.TimedDress.cs`
- `src/LocalEdition.Server/DressService.TimedDressPublication.cs`
- `src/LocalEdition.Server/DressService.cs`
- `src/LocalEdition.Server/TimedDressProtocol.cs`

## Audit Trail

- EXTRACTED: 104 (97%)
- INFERRED: 3 (3%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*