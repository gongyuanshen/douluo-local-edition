using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// Authoritative read-only same-zone friendly spar (CMD 267 StartFriendlyBattle).
// Does not consume stamina/energy/attempts or mutate any persistent role, wallet, inventory or ranking state.
public sealed class FriendlyBattleService
{
    public const string RuleVersion = "friendly-battle-v1";
    public const uint StageId = 1;

    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly Lazy<DungeonService> _dungeon;
    private readonly Func<int, int> _draw;

    public FriendlyBattleService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? draw = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogRoot);
        _store = store;
        _clock = clock;
        _draw = draw ?? RandomNumberGenerator.GetInt32;
        var growth = new HeroGrowth(
            Path.Combine(catalogRoot, "formation-catalog.json"),
            Path.Combine(catalogRoot, "partner-development-catalog.json"));
        _dungeon = new(() => new(store, clock, new DungeonCatalog(catalogRoot),
            Path.Combine(catalogRoot, "ItemCatalog.bytes"), growth));
    }

    public BattleResult Start(ulong accountId, StartFriendlyBattleRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OperationId.Length != 16 || request.TargetPlayerId == 0 ||
            !request.Equals(new StartFriendlyBattleRequest { TargetPlayerId = request.TargetPlayerId, OperationId = request.OperationId }))
            throw new CommandRejectedException(ResultCode.BadPayload, "好友切磋需要有效的目标玩家编号与16字节操作号。");
        if (request.TargetPlayerId == accountId)
            throw new CommandRejectedException(ResultCode.InvalidRoleSelection, "不能与自己发起好友切磋。");

        var prepared = _store.ReadActivityProjection(data =>
        {
            ForbiddenService.RequireCurrent(data);

            var attacker = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
                ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "好友切磋需要已认证的本地账号。");
            if (attacker.World is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "好友切磋需要先创建角色。");

            var defender = data.Accounts.SingleOrDefault(row => row.AccountId == request.TargetPlayerId && row.World is not null)
                ?? throw new CommandRejectedException(ResultCode.InvalidRoleSelection, "切磋目标角色不存在于当前区服。");

            if (!ForbiddenFriendService.AreFriends(data, accountId, defender.AccountId) ||
                data.FriendEnergy?.Blocks.Any(row =>
                    row.AccountId == accountId && row.TargetId == defender.AccountId ||
                    row.AccountId == defender.AccountId && row.TargetId == accountId) == true)
                throw new CommandRejectedException(ResultCode.RequestConflict, "仅可向同服互为好友的玩家发起切磋。");

            var now = _clock.GetUtcNow();
            var attackerWorld = PrepareWorldSnapshot(data, attacker, now);
            var defenderWorld = PrepareWorldSnapshot(data, defender, now);
            var attackerEquipmentKeys = ActivityReceiptReadIndex.PublishedEquipmentKeys(data, attacker.AccountId);
            var defenderEquipmentKeys = ActivityReceiptReadIndex.PublishedEquipmentKeys(data, defender.AccountId);
            var training = new DungeonService.BattleTrainingInputs();

            var allies = _dungeon.Value.PrepareCurrentBattlePlayersWithEquipmentKeys(
                data, attacker, attackerWorld, now, attackerEquipmentKeys, dressPvp: true, training: training);
            var enemies = _dungeon.Value.PrepareCurrentBattlePlayersWithEquipmentKeys(
                data, defender, defenderWorld, now, defenderEquipmentKeys, dressPvp: true, training: training)
                .Select(actor => actor with { Position = actor.HiddenWeapon is null ? checked(actor.Position + 6) : 14u })
                .ToArray();

            var targetName = defenderWorld.Profile.Baseline.Role.Name;
            if (string.IsNullOrWhiteSpace(targetName))
                throw new InvalidDataException("Friendly battle target role name is blank.");

            return (Allies: allies, Enemies: enemies, TargetName: targetName);
        });

        var battleId = BattleIdentity(accountId, request.TargetPlayerId, request.OperationId);
        var battle = DungeonBattleSimulation.Simulate(
            battleId,
            new BattleScenario(StageId, RuleVersion) { BattleType = 8 },
            prepared.Allies.Concat(prepared.Enemies).ToArray(),
            _draw);

        var won = battle.Script.Completion == BattleCompletionReason.Victory;
        var stateOps = new FriendlyBattleStateOps
        {
            TargetPlayerId = request.TargetPlayerId,
            TargetName = prepared.TargetName,
            Won = won
        };

        return Envelope(battle, stateOps);
    }

    private static EnterWorldResponse PrepareWorldSnapshot(SaveData data, AccountRecord account, DateTimeOffset now)
    {
        var world = WorldService.ReadSavedWorld(account);
        world = GuildResearchEffects.Bind(world, GuildResearchEffects.Capture(data, account.AccountId));
        TitleService.RefreshWorld(data, account, world, now);
        NightMarketBuffEffects.Evaluate(world, now);
        return world;
    }

    private static ulong BattleIdentity(ulong accountId, ulong targetPlayerId, ByteString operationId)
    {
        Span<byte> input = stackalloc byte[34];
        BinaryPrimitives.WriteUInt64LittleEndian(input, accountId);
        BinaryPrimitives.WriteUInt16LittleEndian(input[8..], 267);
        BinaryPrimitives.WriteUInt64LittleEndian(input[10..], targetPlayerId);
        operationId.Span.CopyTo(input[18..]);
        var id = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(input));
        return id != 0 ? id : 1UL;
    }

    private static BattleResult Envelope(DungeonBattleRun battle, FriendlyBattleStateOps stateOps)
    {
        var rawScript = battle.Script.ToByteArray();
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(rawScript);

        var stateOpsBytes = stateOps.ToByteArray();
        if (stateOpsBytes.Length == 0)
            throw new InvalidDataException("Friendly battle stateOps must not be empty.");

        return new BattleResult
        {
            BattleId = battle.Script.BattleId,
            Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(buffer.ToArray()),
            FrozenScriptUncompressedSize = checked((uint)rawScript.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(rawScript)),
            StateOps = ByteString.CopyFrom(stateOpsBytes),
            Settlement = new BattleSettlement
            {
                Completion = battle.Script.Completion,
                Rounds = battle.Script.Rounds,
                Damage = battle.Script.Events.LastOrDefault()?.Completed?.TotalFriendDamage ?? 0UL,
                SkipAllowed = false
            }
        };
    }
}
