using System.Globalization;
using System.Security.Cryptography;
using DLHH.Protocol.Awakening.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class HeroAwakeningService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
{
    public EquipHeroAwakeningSlotResponse Equip(ulong accountId, EquipHeroAwakeningSlotRequest request)
    {
        if (request.SlotPosition is < 1 or > 4)
            throw Reject(ResultCode.HeroAwakeningSlotInvalid, "Awakening slot position must be 1 through 4.");
        return new() { Mutation = Execute(accountId, 111, request.OperationId, request, request.HeroInstanceId, (_, world, hero, _, mutation) =>
        {
            RequireNotMaxed(hero);
            var index = checked((int)request.SlotPosition - 1);
            if (hero.AwakeningItemIds[index] != 0)
                throw Reject(ResultCode.HeroAwakeningSlotInvalid, "The awakening slot is already equipped.");
            var id = growth.Awakening.Level(hero.HeroDefinitionId, hero.AwakeningLevel + 1).ItemIds[index];
            RequireItemQuantity(world, id, 1);
            DebitItem(world, id, 1);
            hero.AwakeningItemIds[index] = id;
            mutation.Items.Add(new ItemStack { ItemId = id });
        }) };
    }

    public ComposeHeroAwakeningItemResponse Compose(ulong accountId, ComposeHeroAwakeningItemRequest request)
    {
        if (request.ItemId == 0 || request.Quantity == 0)
            throw Reject(ResultCode.BadPayload, "Awakening composition requires an item ID and positive quantity.");
        return new() { Mutation = Execute(accountId, 112, request.OperationId, request, 0, (_, world, _, _, mutation) =>
        {
            var item = RequireItem(request.ItemId);
            if (item.Materials.Count == 0)
                throw Reject(ResultCode.HeroAwakeningRuleChanged, "The awakening material has no composition recipe.");
            var coins = checked(item.RecipeCoinCost * request.Quantity);
            var costs = item.Materials.Select(cost => new CultivationCost(cost.ItemId, checked(cost.Quantity * request.Quantity))).ToArray();
            foreach (var cost in costs) RequireItemQuantity(world, cost.ItemId, cost.Quantity);
            RequireCoins(world, coins);
            var target = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == item.DefinitionId);
            var quantity = checked((target?.Quantity ?? 0) + request.Quantity);
            foreach (var cost in costs)
            {
                DebitItem(world, cost.ItemId, cost.Quantity);
                mutation.Items.Add(new ItemStack { ItemId = cost.ItemId });
            }
            world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2).Balance -= coins;
            if (target is null) world.Inventory.Baseline.Items.Add(new ItemStack { ItemId = item.DefinitionId, Quantity = quantity });
            else target.Quantity = quantity;
            mutation.Items.Add(new ItemStack { ItemId = item.DefinitionId });
            mutation.Currencies.Add(new CurrencyBalance { CurrencyId = 2 });
        }) };
    }

    public DecomposeHeroAwakeningItemResponse Decompose(ulong accountId, DecomposeHeroAwakeningItemRequest request)
    {
        if (request.ItemId == 0 || request.Quantity == 0)
            throw Reject(ResultCode.BadPayload, "Awakening decomposition requires an item ID and positive quantity.");
        return new() { Mutation = Execute(accountId, 113, request.OperationId, request, 0, (_, world, _, _, mutation) =>
        {
            var item = RequireItem(request.ItemId);
            RequireItemQuantity(world, item.DefinitionId, request.Quantity);
            var reward = checked(item.DecomposeReturn * request.Quantity);
            var essence = world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == 58);
            var balance = checked((essence?.Balance ?? 0) + reward);
            DebitItem(world, item.DefinitionId, request.Quantity);
            // First decomposition creates this earned currency; no existing saved currency is repaired or replaced.
            if (essence is null) world.Wallet.Baseline.Currencies.Add(new CurrencyBalance { CurrencyId = 58, Balance = balance });
            else essence.Balance = balance;
            mutation.Items.Add(new ItemStack { ItemId = item.DefinitionId });
            mutation.Currencies.Add(new CurrencyBalance { CurrencyId = 58 });
            mutation.Rewards.Add(new HeroAwakeningRewardSummary { RewardType = 58, DefinitionId = 50003, Quantity = reward });
        }) };
    }

    public SetHeroAwakeningItemMarkResponse SetMark(ulong accountId, SetHeroAwakeningItemMarkRequest request)
    {
        if (request.ItemId == 0) throw Reject(ResultCode.BadPayload, "Awakening marking requires an item ID.");
        return new() { Mutation = Execute(accountId, 114, request.OperationId, request, 0, (_, world, _, _, _) =>
        {
            RequireItem(request.ItemId);
            var marks = world.Formation.Baseline.MarkedAwakeningItemIds;
            if (request.Marked && !marks.Contains(request.ItemId)) marks.Add(request.ItemId);
            if (!request.Marked) marks.Remove(request.ItemId);
            var ordered = marks.Order().ToArray(); marks.Clear(); marks.Add(ordered);
        }) };
    }

    public AdvanceHeroAwakeningResponse Advance(ulong accountId, AdvanceHeroAwakeningRequest request) => new()
    {
        Mutation = Execute(accountId, 115, request.OperationId, request, request.HeroInstanceId, (account, world, hero, partners, mutation) =>
        {
            RequireNotMaxed(hero);
            var row = growth.Awakening.Level(hero.HeroDefinitionId, hero.AwakeningLevel + 1);
            var statesById = PartnerDevelopmentService.IndexStatesById(partners.States);
            var disposable = new PartnerDevelopmentService.DisposableIndex(world);
            var materials = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes)
                .Where(candidate => candidate.HeroInstanceId != hero.HeroInstanceId && candidate.HeroDefinitionId == hero.HeroDefinitionId &&
                    disposable.IsUnoccupiedInWorld(candidate.HeroInstanceId) &&
                    !ForbiddenPatrolService.IsPartnerOccupied(account,candidate.HeroInstanceId) &&
                    PartnerDevelopmentService.Pristine(candidate, PartnerDevelopmentService.GetSingleState(statesById, candidate.HeroInstanceId), account))
                .OrderBy(candidate => candidate.HeroInstanceId.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal)
                .Take(checked((int)row.SamePartnerCost)).Select(candidate => candidate.HeroInstanceId).ToArray();
            var installed = 0;
            for (var index = 0; index < 4; index++)
            {
                if (hero.AwakeningItemIds[index] != 0 || Quantity(world, row.ItemIds[index]) == 0) continue;
                var slotItemId = row.ItemIds[index];
                DebitItem(world, slotItemId, 1);
                hero.AwakeningItemIds[index] = slotItemId;
                if (!mutation.Items.Any(item => item.ItemId == slotItemId))
                    mutation.Items.Add(new ItemStack { ItemId = slotItemId });
                installed++;
            }
            ResultCode? failure = null;
            string reason = string.Empty;
            if (hero.Level < row.MinimumLevel || world.Profile.Baseline.Role.Level < row.MinimumLevel)
            { failure = ResultCode.HeroAwakeningLocked; reason = $"Awakening level {row.Level} requires player and hero level {row.MinimumLevel}."; }
            else if (hero.AwakeningItemIds.Any(id => id == 0) || Quantity(world, row.PillItemId) < row.PillCost)
            { failure = ResultCode.HeroAwakeningItemNotEnough; reason = "Awakening requires all four prescribed slots and sufficient awakening pills."; }
            else if (world.Wallet.Baseline.Currencies.Single(currency => currency.CurrencyId == 2).Balance < row.BoundCoinCost)
            { failure = ResultCode.HeroAwakeningSoulCoinNotEnough; reason = $"Awakening level {row.Level} requires {row.BoundCoinCost} soul coins."; }
            else if (materials.Length != row.SamePartnerCost)
            { failure = ResultCode.HeroAwakeningHeroMaterialNotEnough; reason = $"Awakening level {row.Level} requires {row.SamePartnerCost} unequipped, uncultivated same-definition partners."; }
            if (failure.HasValue)
            {
                if (installed == 0) throw Reject(failure.Value, reason);
            }
            else
            {
                DebitItem(world, row.PillItemId, row.PillCost);
                world.Wallet.Baseline.Currencies.Single(currency => currency.CurrencyId == 2).Balance -= row.BoundCoinCost;
                PartnerDevelopmentService.Remove(world, partners, materials);
                mutation.RemovedHeroInstanceIds.Add(materials);
                hero.AwakeningLevel++;
                for (var index = 0; index < 4; index++) hero.AwakeningItemIds[index] = 0;
            }
            mutation.Items.Add(new ItemStack { ItemId = row.PillItemId });
            mutation.Currencies.Add(new CurrencyBalance { CurrencyId = 2 });
        })
    };

    private HeroAwakeningMutation Execute(ulong accountId, uint command, ByteString operationId, IMessage request,
        ulong heroId, Action<AccountRecord, EnterWorldResponse, HeroSummary, GetPartnerDevelopmentStateResponse, HeroAwakeningMutation> apply)
    {
        if (operationId.Length != 16 || command is 111 or 115 && heroId == 0)
            throw Reject(ResultCode.BadPayload, "Awakening requires a 16-byte operation ID and a nonzero target hero where applicable.");
        var key = $"{accountId}/{command}/{Convert.ToHexString(operationId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return store.Commit(data =>
        {
            data.Operations.TryGetValue(key, out var committed);
            if (committed is not null && committed.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "Awakening operation ID was committed with different parameters.");
            var (account, world, hero, partners, partner) = heroes.ReadRole(data, accountId, command is 111 or 115 ? heroId : 1);
            if (committed is not null)
            {
                var replay = ReadReceipt(committed.Response, operationId, command);
                ValidateSourceReceipt(replay, command);
                if (command is 111 or 115 && !DivinitySourceCatalog.HistoricalDefinitionMatches(replay.Hero, hero))
                    throw new InvalidDataException("Committed awakening receipt targets a different hero from its request.");
                Reconcile(replay, world, hero, command);
                replay.Replayed = true;
                return replay;
            }
            if (command is 111 or 115 && !growth.Awakening.IsAvailable(hero.HeroDefinitionId))
                throw Reject(ResultCode.UnsupportedCommand, "This partner's source feature flags do not enable awakening.");
            if (command is 111 or 115 && (hero.Level < 50 || world.Profile.Baseline.Role.Level < 50))
                throw Reject(ResultCode.HeroAwakeningLocked, "Awakening equipment and advancement require player and hero level 50.");
            var investmentCapture=PartnerInvestmentLedger.Capture(account,hero.HeroInstanceId,world,partners);
            var mutation = new HeroAwakeningMutation { OperationId = operationId };
            apply(account, world, hero, partners, mutation);
            if (command is 111 or 115)
            {
                growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            }
            Reconcile(mutation, world, hero, command);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();
            var receipt = Response(command, mutation).ToByteArray();
            ValidateReceipt(receipt, operationId, command);
            ValidateSourceReceipt(mutation, command);
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = receipt, CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds()
            });
            if(hero.HeroInstanceId>1 && command is 111 or 115) PartnerInvestmentLedger.Seal(data,key,investmentCapture,command==111?"AwakeningEquip":"AwakeningAdvance",PartnerInvestmentLedger.DevelopmentSource);
            return mutation;
        });
    }

    private AwakeningItemRow RequireItem(uint id) => growth.Awakening.Items.SingleOrDefault(item => item.DefinitionId == id)
        ?? throw Reject(ResultCode.HeroAwakeningRuleChanged, $"Item {id} is not a published awakening material.");

    private void ValidateSourceReceipt(HeroAwakeningMutation mutation, uint command)
    {
        if (command is not (111 or 115)) return;
        growth.Awakening.Validate(mutation.Hero);
        if (command == 115 && mutation.Hero.AwakeningItemIds.All(id => id == 0))
        {
            if (mutation.Hero.AwakeningLevel == 0 || mutation.RemovedHeroInstanceIds.Count !=
                growth.Awakening.Level(mutation.Hero.HeroDefinitionId, mutation.Hero.AwakeningLevel).SamePartnerCost)
                throw new InvalidDataException("Committed awakening advancement has an invalid same-partner consumption count.");
        }
        else if (mutation.RemovedHeroInstanceIds.Count != 0)
            throw new InvalidDataException("Committed awakening installation cannot consume same-partner materials.");
    }

    private static void RequireNotMaxed(HeroSummary hero)
    {
        if (hero.AwakeningLevel == AwakeningCatalog.MaximumLevel)
            throw Reject(ResultCode.HeroAwakeningMaxed, $"Awakening has reached the maximum level {AwakeningCatalog.MaximumLevel}.");
    }
    private static ulong Quantity(EnterWorldResponse world, uint id) =>
        world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == id)?.Quantity ?? 0;
    private static void RequireItemQuantity(EnterWorldResponse world, uint id, ulong quantity)
    {
        if (Quantity(world, id) < quantity)
            throw Reject(ResultCode.HeroAwakeningItemNotEnough, $"Awakening requires {quantity} units of item {id}.");
    }
    private static void RequireCoins(EnterWorldResponse world, ulong coins)
    {
        if (world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2).Balance < coins)
            throw Reject(ResultCode.HeroAwakeningSoulCoinNotEnough, $"Awakening requires {coins} soul coins.");
    }
    private static void DebitItem(EnterWorldResponse world, uint id, ulong quantity)
    {
        var stack = world.Inventory.Baseline.Items.Single(item => item.ItemId == id);
        stack.Quantity = checked(stack.Quantity - quantity);
        if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);
    }
    private static void Reconcile(HeroAwakeningMutation mutation, EnterWorldResponse world, HeroSummary hero, uint command)
    {
        foreach (var item in mutation.Items) item.Quantity = Quantity(world, item.ItemId);
        for (var index = 0; index < mutation.Currencies.Count; index++)
            mutation.Currencies[index] = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == mutation.Currencies[index].CurrencyId).Clone();
        mutation.Hero = command is 111 or 115 ? hero.Clone() : null;
        mutation.Formation = world.Formation.Baseline.Clone();
        mutation.Formation.Heroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.Clone()));
        mutation.MarkedItemIds.Clear(); mutation.MarkedItemIds.Add(world.Formation.Baseline.MarkedAwakeningItemIds);
    }
    private static IMessage Response(uint command, HeroAwakeningMutation mutation) => command switch
    {
        111 => new EquipHeroAwakeningSlotResponse { Mutation = mutation },
        112 => new ComposeHeroAwakeningItemResponse { Mutation = mutation },
        113 => new DecomposeHeroAwakeningItemResponse { Mutation = mutation },
        114 => new SetHeroAwakeningItemMarkResponse { Mutation = mutation },
        115 => new AdvanceHeroAwakeningResponse { Mutation = mutation },
        _ => throw new InvalidDataException("Unknown awakening receipt command.")
    };

    public static void ValidateReceipt(byte[] receipt, ByteString operationId, uint commandId) => ReadReceipt(receipt, operationId, commandId);

    private static HeroAwakeningMutation ReadReceipt(byte[] receipt, ByteString operationId, uint command)
    {
        HeroAwakeningMutation value;
        try
        {
            value = command switch
            {
                111 => EquipHeroAwakeningSlotResponse.Parser.ParseFrom(receipt).Mutation,
                112 => ComposeHeroAwakeningItemResponse.Parser.ParseFrom(receipt).Mutation,
                113 => DecomposeHeroAwakeningItemResponse.Parser.ParseFrom(receipt).Mutation,
                114 => SetHeroAwakeningItemMarkResponse.Parser.ParseFrom(receipt).Mutation,
                115 => AdvanceHeroAwakeningResponse.Parser.ParseFrom(receipt).Mutation,
                _ => throw new InvalidDataException("Unknown awakening receipt command.")
            };
        }
        catch (InvalidProtocolBufferException error) { throw new InvalidDataException("Committed awakening response protobuf is invalid.", error); }
        if (value is null || operationId.Length != 16 || !value.OperationId.Equals(operationId) || value.Replayed ||
            value.RemovedHeroInstanceIds.Any(id => id <= 1) ||
            value.RemovedHeroInstanceIds.Distinct().Count() != value.RemovedHeroInstanceIds.Count ||
            (command != 115 && value.RemovedHeroInstanceIds.Count != 0) || value.Formation is null || value.Formation.CombatPower == 0 ||
            value.Formation.Heroes.Count < 1 || value.Formation.Formations.Count != 1 ||
            value.Items.Select(item => item.ItemId).Distinct().Count() != value.Items.Count ||
            value.Currencies.Select(currency => currency.CurrencyId).Distinct().Count() != value.Currencies.Count ||
            value.MarkedItemIds.Any(id => !IsMaterial(id)) || value.MarkedItemIds.Distinct().Count() != value.MarkedItemIds.Count ||
            !value.MarkedItemIds.SequenceEqual(value.Formation.MarkedAwakeningItemIds))
            throw new InvalidDataException("Committed awakening receipt identity, resources or formation is invalid.");
        var hero = command is 111 or 115 ? value.Hero : value.Formation.Heroes.FirstOrDefault(row => row.HeroInstanceId == 1);
        if (hero is null)
            throw new InvalidDataException("Committed awakening receipt is missing its target hero.");
        HeroDevelopmentService.ValidateFormationReceipt(value.Formation, hero);
        var minimumLevel = command is 111 or 115 ? 50u : 1u;
        var formationHeroIds = new HashSet<ulong>(value.Formation.Heroes.Count);
        foreach (var row in value.Formation.Heroes) formationHeroIds.Add(row.HeroInstanceId);
        if (hero.HeroInstanceId == 0 || hero.HeroDefinitionId == 0 ||
            hero.HeroInstanceId == 1 && (!DivinitySourceCatalog.IsProtagonistDefinition(hero.HeroDefinitionId) || value.RemovedHeroInstanceIds.Count != 0) ||
            hero.Level < minimumLevel || hero.Level > 180 ||
            value.RemovedHeroInstanceIds.Any(formationHeroIds.Contains) ||
            value.RemovedHeroInstanceIds.Count > 0 && (hero.AwakeningLevel == 0 || hero.AwakeningItemIds.Any(id => id != 0)) ||
            hero.AwakeningLevel > AwakeningCatalog.MaximumLevel || hero.AwakeningItemIds.Count != 4 ||
            hero.AwakeningItemIds.Any(id => id != 0 && !IsMaterial(id)) ||
            hero.AwakeningLevel == AwakeningCatalog.MaximumLevel && hero.AwakeningItemIds.Any(id => id != 0) ||
            hero.Attack == 0 || hero.Health == 0 || hero.PhysicalDefense == 0 || hero.MagicDefense == 0 ||
            (command is 111 or 115 ? !value.Hero.Equals(hero) : value.Hero is not null))
            throw new InvalidDataException("Committed awakening receipt hero or lineup is invalid.");
        var validResources = command switch
        {
            111 => value.Items.Count == 1 && IsMaterial(value.Items[0].ItemId) && value.Currencies.Count == 0 &&
                hero.AwakeningLevel < AwakeningCatalog.MaximumLevel && hero.AwakeningItemIds.Contains(value.Items[0].ItemId),
            112 => value.Items.Count >= 2 && value.Items.All(item => IsMaterial(item.ItemId)) &&
                value.Currencies.Count == 1 && value.Currencies[0].CurrencyId == 2,
            113 => value.Items.Count == 1 && IsMaterial(value.Items[0].ItemId) && value.Currencies.Count == 1 && value.Currencies[0].CurrencyId == 58,
            114 => value.Items.Count == 0 && value.Currencies.Count == 0,
            115 => value.Items.Count is >= 1 and <= 5 && value.Items.Count(item => item.ItemId == 40043) == 1 &&
                value.Items.All(item => item.ItemId == 40043 || IsMaterial(item.ItemId)) && value.Currencies.Count == 1 && value.Currencies[0].CurrencyId == 2,
            _ => false
        };
        if (!validResources || (command == 113 ? value.Rewards.Count != 1 || value.Rewards[0].RewardType != 58 ||
            value.Rewards[0].DefinitionId != 50003 || value.Rewards[0].Quantity == 0 : value.Rewards.Count != 0))
            throw new InvalidDataException("Committed awakening resource or reward shape does not match its command.");
        return value;
    }
    private static bool IsMaterial(uint id) =>
        id == AwakeningCatalog.ExtensionItemId ||
        id / 100 is >= 491 and <= 498 && id % 100 >= 1 && id % 100 <= (id / 100 <= 492 ? 12u : 9u);
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
