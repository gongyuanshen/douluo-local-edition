using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed partial class DragonLegendService
{
    internal static void ActivateBotFill(SaveData data, string beforeSaveSha256, long at)
    {
        var dragon = RequireState(data);
        var activation = new DragonLegendBotFillActivation(DragonLegendBotFill.Version, DragonLegendBotFill.ContractSha256,
            beforeSaveSha256, dragon.Sequence, DomainHash(dragon), at, "");
        data.DragonLegendBotFillActivation = activation with { Signature = Convert.ToHexString(SignBotFill(data, activation)) };
    }

    private static byte[] SignBotFill(SaveData data, DragonLegendBotFillActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("DragonLegend robot fill activation requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));

    private static void ValidateBotFillActivation(SaveData data, DragonLegendWorldState? dragon,
        (ulong Sequence, long AtMs, string DomainSha256)? boundary)
    {
        if (data.DragonLegendBotFillActivation is not { } activation) return;
        if (dragon is null || data.DragonLegendTeamP2bActivation is not { } teamP2b ||
            activation.Version != DragonLegendBotFill.Version || activation.ContractSha256 != DragonLegendBotFill.ContractSha256 ||
            !Hex(activation.BeforeSaveSha256) || !Hex(activation.BeforeDragonSha256) || !Hex(activation.Signature) ||
            activation.BeforeDragonSequence < teamP2b.BeforeDragonSequence || activation.AtMs < teamP2b.AtMs ||
            boundary is not { } original || original.Sequence != activation.BeforeDragonSequence ||
            original.AtMs > activation.AtMs || original.DomainSha256 != activation.BeforeDragonSha256 ||
            !CryptographicOperations.FixedTimeEquals(SignBotFill(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("DragonLegend robot fill activation has no exact signed DragonLegend prefix.");
    }

    private static bool IsBotFillActiveAt(SaveData data, ulong sequence) =>
        data.DragonLegendBotFillActivation is { } activation && sequence > activation.BeforeDragonSequence;

    private static ulong HumanPower(DragonLegendBattleRole role) => DragonLegendBotFill.RealPower(role);

    // The earliest queued team whose F29 wait elapsed, with every real role online, settled and still entitled to a reward.
    private KeyValuePair<uint, DragonLegendTeamRecord>? BotFillCandidate(DragonLegendBotFillActivation? activation, ulong sequence,
        DragonLegendWorldState state, HashSet<ulong> online, long at)
    {
        if (activation is null || sequence <= activation.BeforeDragonSequence || at < activation.AtMs) return null;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        foreach (var pair in state.Teams.Where(row => row.Value.Queue is not null)
                     .OrderBy(row => row.Value.Queue!.EnqueuedAtMs).ThenBy(row => row.Key))
        {
            var team = pair.Value;
            if (DragonLegendBotFill.Due(team, at) && team.Members.Keys.All(online.Contains) && CanMatch(state, team) &&
                team.Members.Keys.All(id => Remaining(state.Players.GetValueOrDefault(id), now) > 0))
                return pair;
        }
        return null;
    }

    private static void RequirePartialStart(DragonLegendWorldState state, DragonLegendTeamRecord team, long at)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        if (team.Members.Keys.Any(id => state.Players.GetValueOrDefault(id)?.Pending is not null))
            throw Reject(Changed, "队员确认旧战果后才能开战。");
        if (team.Members.Keys.Any(id => Remaining(state.Players.GetValueOrDefault(id), now) == 0))
            throw Reject(RoomUnavailable, "机器人补席需要每名真人队员都有挑战次数。");
    }
}
