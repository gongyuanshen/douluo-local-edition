# Timed Dress Sync Protocol

> 13 nodes · cohesion 0.35

## Key Concepts

- **OperateDressResponse** (13 connections)
- **DressService.ProjectTimed()** (11 connections) — `src/LocalEdition.Server/DressService.TimedDressPublication.cs`
- **TimedDressSyncProtocol.Read()** (8 connections) — `src/LocalEdition.Server/TimedDressSyncProtocol.cs`
- **TimedDressSync** (7 connections) — `src/LocalEdition.Server/TimedDressSyncProtocol.cs`
- **TimedDressSyncProtocol.Stamp()** (7 connections) — `src/LocalEdition.Server/TimedDressSyncProtocol.cs`
- **TimedDressSyncProtocol** (6 connections) — `src/LocalEdition.Server/TimedDressSyncProtocol.cs`
- **LocalStore.ReadPublishedTimedDress()** (5 connections) — `src/LocalEdition.Server/LocalStore.cs`
- **TimedDressSyncProtocol.Without()** (5 connections) — `src/LocalEdition.Server/TimedDressSyncProtocol.cs`
- **TimedDressSyncProtocol.HasSync()** (4 connections) — `src/LocalEdition.Server/TimedDressSyncProtocol.cs`
- **TimedDressSyncProtocol.Validate()** (4 connections) — `src/LocalEdition.Server/TimedDressSyncProtocol.cs`
- **DressService.PollTimedState()** (3 connections) — `src/LocalEdition.Server/DressService.TimedDressPublication.cs`
- **TimedDressSync.TimedDressSync()** (3 connections) — `src/LocalEdition.Server/TimedDressSyncProtocol.cs`
- **DressDomainBlock** (1 connections)

## Relationships

- [Dress Service](Dress_Service.md) (6 shared connections)
- [Dress Service History](Dress_Service_History.md) (4 shared connections)
- [Account Auth & World Entry](Account_Auth_&_World_Entry.md) (3 shared connections)
- [TCP Gateway Session & Workers](TCP_Gateway_Session_&_Workers.md) (2 shared connections)
- [LocalStore Transactions & Paid History](LocalStore_Transactions_&_Paid_History.md) (2 shared connections)
- [Growth Protocol Definitions](Growth_Protocol_Definitions.md) (2 shared connections)
- [Domain Data Migrations](Domain_Data_Migrations.md) (1 shared connections)
- [AccountRecord Persistence Model](AccountRecord_Persistence_Model.md) (1 shared connections)
- [World Publication Policy](World_Publication_Policy.md) (1 shared connections)
- [Growth Domain Protocol](Growth_Domain_Protocol.md) (1 shared connections)

## Source Files

- `src/LocalEdition.Server/DressService.TimedDressPublication.cs`
- `src/LocalEdition.Server/LocalStore.cs`
- `src/LocalEdition.Server/TimedDressSyncProtocol.cs`

## Audit Trail

- EXTRACTED: 47 (94%)
- INFERRED: 3 (6%)
- AMBIGUOUS: 0 (0%)

---

*Part of the graphify knowledge wiki. See [index](index.md) to navigate.*