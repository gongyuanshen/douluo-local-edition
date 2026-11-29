using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulBoneRobService
{
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly SoulBoneRobCatalog _catalog;
    private readonly HeroGrowth _growth;
    private readonly HeroDevelopmentService _heroes;
    private readonly AcquisitionRewards _rewards;
    private readonly DungeonCatalog _dungeonCatalog;
    private readonly DungeonService _dungeon;
    private readonly IReadOnlyDictionary<uint, string> _itemNames;
    private readonly Func<int, int> _draw;
    private readonly Func<int, int> _battleDraw;

    public SoulBoneRobService(LocalStore store, TimeProvider clock, string catalogRoot,
        Func<int, int>? draw = null, Func<int, int>? battleDraw = null)
    {
        _store = store; _clock = clock;
        _catalog = new(catalogRoot);
        _growth = new(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        _heroes = new(store, clock, _growth); _rewards = new(catalogRoot);
        _dungeonCatalog = new(catalogRoot);
        _dungeon = new(store, clock, _dungeonCatalog, Path.Combine(catalogRoot, "ItemCatalog.bytes"), _growth);
        _draw = draw ?? RandomNumberGenerator.GetInt32; _battleDraw = battleDraw ?? RandomNumberGenerator.GetInt32;
        var inventoryItems = new InventoryCatalog(catalogRoot).Items;
        _itemNames = inventoryItems.Definitions.ToDictionary(row => row.DefinitionId, row => row.Name);
        var sausage = inventoryItems.Definitions.Single(row => row.DefinitionId == 40002).DirectResourceUse;
        if (_catalog.SoulBones.Source.RobEnergyCurrencyId != 8 || _catalog.SoulBones.Source.RobEnergyCost != 2 ||
            _catalog.SoulBones.Source.RobEnergyItemId != 40002 || _catalog.SoulBones.Source.RobEnergyItemRestore != 10 ||
            sausage is null || sausage.CurrencyId != 8 || sausage.AmountPerItem != 10 || sausage.UseLimit < 2 || !sausage.AllowLastItemOverflow)
            throw new InvalidDataException("Soul-bone robbery and existing source sausage-use contracts disagree.");
    }

    public static SoulBoneRobSaveState NewWorld() => new()
        { RuleVersion = SoulBoneRobCatalog.Version, SourceSha256 = SoulBoneRobCatalog.ManifestSha256 };
    public static SoulBoneRobAccountState NewAccount() => new()
        { RuleVersion = SoulBoneRobCatalog.Version, SourceSha256 = SoulBoneRobCatalog.ManifestSha256,
          CandidateDefinitionIds = [], CandidateDraws = [] };

    public static void InitializeAchievements(EnterWorldResponse world)
    {
        var block = Block(world);
        if (block.Achievements.Count != 0) throw new InvalidDataException("New soul-bone achievements must begin from an explicitly empty source domain.");
        block.Achievements.Add(SoulBoneRobCatalog.AchievementIds().Select(id => new SoulBoneAchievementState { AchievementDefinitionId = id }));
    }

    public ListSoulBoneRobOpponentsResponse ListOpponents(ulong accountId, ListSoulBoneRobOpponentsRequest request)
    {
        var fragment = Fragment(request.FragmentItemId);
        return _store.Commit(data =>
        {
            var (account, world, _, _, _) = Read(data, accountId);
            RequireSibling(world, fragment.DefinitionId);
            if (data.SoulBoneRob?.PvpActivation is not null)
                return ListPvpAwareOpponents(data, account, world, request.FragmentItemId, fragment);
            account.SoulBoneRob!.CandidatePlayerAccountIds = null;
            return ListNpcOnlyOpponents(account, world, request.FragmentItemId, fragment);
        });
    }

    private ListSoulBoneRobOpponentsResponse ListNpcOnlyOpponents(AccountRecord account, EnterWorldResponse world,
        uint fragmentItemId, (uint DefinitionId, uint Quality) fragment)
    {
        var candidates = _catalog.Npcs.Keys.Order().ToList();
        var selected = new List<uint>(); var draws = new List<SoulBoneRobRandomDraw>();
        for (uint index = 0; index < 3; index++)
        {
            var pick = Draw(draws, index + 1, "candidate", candidates.Count);
            selected.Add(candidates[pick]); candidates.RemoveAt(pick);
        }
        account.SoulBoneRob!.CandidateFragmentItemId = fragmentItemId;
        account.SoulBoneRob.CandidateDefinitionIds = selected.ToArray(); account.SoulBoneRob.CandidateDraws = draws.ToArray();
        // The native client verifies this cursor against its existing Store. Listing does not mutate it.
        var result = new ListSoulBoneRobOpponentsResponse { State = Block(world).RobState.Clone() };
        result.Opponents.Add(selected.Select(id =>
        {
            var npc = _catalog.Npcs[id];
            return new SoulBoneRobOpponent { OpponentDefinitionId = id, Name = npc.Name, Level = npc.Level,
                SuccessBasisPoints = SoulBoneRobCatalog.SuccessBasisPoints(fragment.Quality) };
        }));
        account.World = world.ToByteArray();
        return result;
    }

    private (AccountRecord Account, EnterWorldResponse World, DLHH.Protocol.Formation.V1.HeroSummary Hero,
        GetPartnerDevelopmentStateResponse Partners, PartnerDevelopmentState Partner) Read(SaveData data, ulong accountId,
        Func<ulong, IReadOnlyList<string>>? equipmentKeys = null)
    {
        _catalog.ValidateSource(); RequireCurrent(data);
        var result = _heroes.ReadRole(data, accountId, committedEquipmentKeys: equipmentKeys?.Invoke(accountId));
        ValidateAccountSource(result.Account, result.World);
        if (result.World.Profile.Baseline.Role.Level < _catalog.SoulBones.Source.FeatureGates.FeatureLevel)
            throw Reject(ResultCode.SoulBoneFeatureLocked, "Soul-bone robbery requires the current published level15 gate.");
        return result;
    }

    private void ValidateAccountSource(AccountRecord account, EnterWorldResponse world)
    {
        var state = account.SoulBoneRob!;
        if (state.CandidateFragmentItemId != 0 && !_catalog.Fragments.ContainsKey(state.CandidateFragmentItemId))
            throw new InvalidDataException("Saved soul-bone NPC list is bound to an unknown source fragment.");
        if (state.CandidatePlayerAccountIds is { } playerIds)
        {
            var playerSlots = playerIds.TakeWhile(id => id != 0).Count();
            if (playerSlots is < 1 or > 2 || playerIds.Skip(playerSlots).Any(id => id != 0))
                throw new InvalidDataException("Saved soul-bone real-player candidate slots must occupy leading positions 0..1.");
            int prevUpper = 0;
            for (var index = 0; index < playerSlots; index++)
            {
                var draw = state.CandidateDraws[index];
                if (draw.Kind != "player-candidate" || draw.Sequence != index + 1 || draw.UpperBound < playerSlots - index ||
                    draw.Value < 0 || draw.Value >= draw.UpperBound || (index > 0 && draw.UpperBound != prevUpper - 1))
                    throw new InvalidDataException("Saved soul-bone real-player candidate draw trace is invalid.");
                prevUpper = draw.UpperBound;
            }
            var remainingNpcs = _catalog.Npcs.Keys.Order().ToList();
            for (var index = playerSlots; index < 3; index++)
            {
                var draw = state.CandidateDraws[index];
                if (draw.Kind != "candidate" || draw.Sequence != index + 1 || draw.UpperBound != remainingNpcs.Count ||
                    draw.Value < 0 || draw.Value >= remainingNpcs.Count || remainingNpcs[draw.Value] != state.CandidateDefinitionIds[index])
                    throw new InvalidDataException("Saved soul-bone NPC backfill list differs from its without-replacement draw evidence.");
                remainingNpcs.RemoveAt(draw.Value);
            }
        }
        else
        {
            var remaining = _catalog.Npcs.Keys.Order().ToList();
            for (var index = 0; index < state.CandidateDraws.Length; index++)
            {
                var draw = state.CandidateDraws[index];
                if (draw.Kind != "candidate" || draw.Sequence != index + 1 || draw.UpperBound != remaining.Count ||
                    draw.Value < 0 || draw.Value >= remaining.Count || remaining[draw.Value] != state.CandidateDefinitionIds[index])
                    throw new InvalidDataException("Saved source NPC list differs from its exact without-replacement selection evidence.");
                remaining.RemoveAt(draw.Value);
            }
        }
        var achievements = Block(world).Achievements.ToDictionary(row => row.AchievementDefinitionId);
        foreach (var definition in _catalog.Achievements.Values)
        {
            var current = achievements[definition.DefinitionId];
            var previous = _catalog.Achievements.Values.SingleOrDefault(row => row.NextDefinitionId == definition.DefinitionId);
            if (current.Claimed && (current.Progress < definition.RequiredProgress || previous is not null && !achievements[previous.DefinitionId].Claimed))
                throw new InvalidDataException("Saved soul-bone achievement claim lacks actual progress or its required previous source claim.");
        }
    }

    public static void RequireCurrent(SaveData data)
    {
        if (data.SoulBoneRob is null)
            throw new InvalidDataException("This historical save requires explicit --migrate-soul-bone-rob <save-path>; achievement history will not be inferred from inventory.");
        ValidateShape(data);
    }

    public static void ValidateShape(SaveData data)
    {
        if (data.SoulBoneRob is null)
        {
            if (data.Accounts.Any(account => account.SoulBoneRob is not null))
                throw new InvalidDataException("A historical save contains partially activated soul-bone robbery state.");
            return;
        }
        if (data.SoulBoneRob.RuleVersion != SoulBoneRobCatalog.Version || data.SoulBoneRob.SourceSha256 != SoulBoneRobCatalog.ManifestSha256)
            throw new InvalidDataException("Soul-bone rob save has unknown source/version metadata.");
        var validRoleAccountIds = data.Accounts.Where(a => a.World is not null).Select(a => a.AccountId).ToHashSet();
        foreach (var account in data.Accounts)
        {
            if (account.World is null)
            {
                if (account.SoulBoneRob is not null) throw new InvalidDataException("Soul-bone rob account state exists without a role.");
                continue;
            }
            var state = account.SoulBoneRob;
            if (state is null || state.RuleVersion != SoulBoneRobCatalog.Version || state.SourceSha256 != SoulBoneRobCatalog.ManifestSha256 ||
                state.CandidateDefinitionIds is null || state.CandidateDraws is null ||
                state.CandidateDefinitionIds.Length is not (0 or 3) ||
                (state.CandidateFragmentItemId == 0) != (state.CandidateDefinitionIds.Length == 0) ||
                state.CandidateDraws.Length != state.CandidateDefinitionIds.Length)
                throw new InvalidDataException($"Account{account.AccountId} has invalid source NPC candidate state.");
            if (state.CandidatePlayerAccountIds is { } playerIds)
            {
                if (data.SoulBoneRob.PvpActivation is null || playerIds.Length != 3 || state.CandidateDefinitionIds.Length != 3)
                    throw new InvalidDataException($"Account{account.AccountId} carries real-player soul-bone candidates without F09 activation.");
                var nonZeroPlayers = playerIds.Where(id => id != 0).ToArray();
                var nonZeroNpcs = state.CandidateDefinitionIds.Where(id => id != 0).ToArray();
                if (nonZeroPlayers.Length is < 1 or > 2 ||
                    nonZeroPlayers.Distinct().Count() != nonZeroPlayers.Length ||
                    nonZeroPlayers.Any(id => id == account.AccountId || !validRoleAccountIds.Contains(id)) ||
                    nonZeroNpcs.Distinct().Count() != nonZeroNpcs.Length ||
                    nonZeroNpcs.Any(id => id is < 1 or > 10) ||
                    Enumerable.Range(0, 3).Any(i => (playerIds[i] != 0) == (state.CandidateDefinitionIds[i] != 0)))
                    throw new InvalidDataException($"Account{account.AccountId} has invalid mixed real-player/NPC soul-bone candidate slots.");
            }
            else if (state.CandidateDefinitionIds.Distinct().Count() != state.CandidateDefinitionIds.Length ||
                     state.CandidateDefinitionIds.Any(id => id is < 1 or > 10))
            {
                throw new InvalidDataException($"Account{account.AccountId} has invalid source NPC candidate state.");
            }
            var block = Block(EnterWorldResponse.Parser.ParseFrom(account.World));
            if (!block.Achievements.Select(row => row.AchievementDefinitionId).Order().SequenceEqual(SoulBoneRobCatalog.AchievementIds()) ||
                block.Achievements.GroupBy(row => row.AchievementDefinitionId / 1000).Any(group => group.Select(row => row.Progress).Distinct().Count() != 1) ||
                block.Achievements.Where(row => row.AchievementDefinitionId is >= 101001 and <= 101025).Any(row => row.Progress != block.RobState.RobCount))
                throw new InvalidDataException($"Account{account.AccountId} has an incomplete or inconsistent92-item achievement cursor.");
        }
    }

    public static void RecordCompose(SaveData data, AccountRecord account, EnterWorldResponse world,
        SoulBoneClientCatalog source, uint definitionId, uint quantity)
    {
        RequireCurrent(data);
        var quality = source.Definitions.Single(row => row.DefinitionId == definitionId).Quality;
        if (quality is >= 3 and <= 5) AddProgress(Block(world), quality + 99, quantity);
    }

    private (uint DefinitionId, uint Quality) Fragment(uint itemId) => _catalog.Fragments.TryGetValue(itemId, out var fragment) ? fragment :
        throw Reject(ResultCode.SoulBoneTargetInvalid, "Requested soul-bone fragment has no exact source recipe.");
    private void RequireSibling(EnterWorldResponse world, uint definitionId)
    {
        if (!_catalog.SoulBones.ComposeRules[definitionId].FragmentItemIds.Any(id => ItemCount(world, id) > 0))
            throw Reject(ResultCode.SoulBoneTargetInvalid, "Single/five robbery requires at least one already owned fragment from this exact source family.");
    }
    private int Draw(ICollection<SoulBoneRobRandomDraw> trace, uint sequence, string kind, int upper)
    {
        var value = _draw(upper);
        if (value < 0 || value >= upper) throw new InvalidDataException($"Soul-bone rob random source is outside0..{upper - 1} for{kind}.");
        trace.Add(new(sequence, kind, upper, value)); return value;
    }
    private static void AddProgress(SoulBoneDomainBlock block, uint group, ulong quantity)
    {
        foreach (var row in block.Achievements.Where(row => row.AchievementDefinitionId / 1000 == group))
            row.Progress = checked(row.Progress + quantity);
        if (group == 101) block.RobState.RobCount = checked(block.RobState.RobCount + quantity);
    }
    private static SoulBoneDomainBlock Block(EnterWorldResponse world) => world.SoulBones.Single(block => block.RobState is not null);
    private static ulong ItemCount(EnterWorldResponse world, uint id) => world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id)?.Quantity ?? 0;
    private static string Key(ulong account, ushort command, ByteString id) => $"{account}/{command}/{Convert.ToHexString(id.Span)}";
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    private static void Operation(ByteString id)
    { if (id.Length != 16) throw Reject(ResultCode.BadPayload, "Soul-bone rob operation requires a16-byte identity."); }
}
