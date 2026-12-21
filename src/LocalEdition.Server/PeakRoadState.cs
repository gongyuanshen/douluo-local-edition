using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record PeakRoadActivation(string Version, string SourceSha256, string BeforeSaveSha256, ulong SystemOwner,
    long AtMs, int PriorCount, string PriorSha256, string Signature);

public sealed record PeakRoadRole(ulong Id, string Name, uint Level, uint Vip, uint Model, uint Quality, uint Avatar,
    uint AvatarBox, int Sex, ulong Power, uint? ArenaRank);

public sealed record PeakRoadOpening(PeakRoadPeriod Period, long ObservedAtMs, int PriorCount, string PriorSha256, uint NextOrdinaryRank, ulong NextOrdinaryBattle, PeakRoadRole[] Roles);

public sealed record PeakRoadFighterInput(byte[] World, byte[] Partners, SoulCoreBattleRoleInputs Inputs,
    HeartMethodProgress? Heart, SoulCoreProgress? Core, TitleState? Titles, DressState? Dress);

public sealed record PeakRoadChallenge(ulong Target, bool Revenge, string RevengeRecord, bool Won, uint Transferred, uint FixedAdded,
    string BattleId, string RecordId, DungeonBattleRandomDraw[] Draws, string ActorSha256, PeakRoadFighterInput AttackerBefore,
    PeakRoadFighterInput DefenderBefore, string WorldAfterSha256, string PartnersAfterSha256);

public sealed record PeakRoadPurchase(bool Revenge, uint AlreadyBought, uint Count, ulong Price, uint Vip,
    ulong DiamondsBefore, ulong DiamondsAfter, byte[] BeforeWorld, string AfterWorldSha256);

public sealed record PeakRoadAchievement(uint Threshold, uint Highest, byte[] BeforeWorld, string AfterWorldSha256);

public sealed record PeakRoadAward(ulong AccountId, uint Rank, uint Total, ulong MailId, byte[] Mail);
public sealed record PeakRoadClosing(PeakRoadPeriod Period, long ObservedAtMs, int PriorCount, string PriorSha256, PeakRoadAward[] Awards);

public sealed record PeakRoadReceipt(string Kind, string Period, ulong Owner, long AtMs, byte[] Request,
    PeakRoadOpening? Opening = null, PeakRoadChallenge? Challenge = null, PeakRoadPurchase? Purchase = null, PeakRoadAchievement? Achievement = null, PeakRoadClosing? Closing = null);

internal sealed record PeakRoadLoss(string Id, ulong Aggressor, ulong Victim, long AtMs, uint Lost, bool Resolved);

internal sealed class PeakRoadParticipant(PeakRoadRole role)
{
    internal PeakRoadRole Role { get; } = role;
    internal PeakRoadTimes Times { get; set; } = PeakRoadTimes.Open();
    internal uint Mobile { get; set; } = PeakRoadRules.InitialBounty(role.ArenaRank);
    internal uint BonusFixed { get; set; }
    internal uint Challenges { get; set; }
    internal uint Wins { get; set; }
    internal uint HighestTotal { get; set; } = PeakRoadRules.InitialBounty(role.ArenaRank);
    internal uint Total(uint fixedAccrual) => checked(Mobile + BonusFixed + fixedAccrual);
}

internal sealed class PeakRoadPeriodState(PeakRoadOpening opening)
{
    internal PeakRoadOpening Opening { get; } = opening;
    internal Dictionary<ulong, PeakRoadParticipant> Players { get; } = opening.Roles.ToDictionary(role => role.Id, role => new PeakRoadParticipant(role));
    internal List<PeakRoadLoss> Losses { get; } = [];
    internal long LastAtMs { get; set; } = opening.ObservedAtMs;
}

public static class PeakRoadMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("PeakRoad activation requires the exact before pair and a positive timestamp.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        ArenaService.RequireCurrent(before);
        if (before.PeakRoad is not null) return new(false, null);
        if (before.ResourceRulesVersion != BanxiaResourceCatalog.Version ||
            before.Operations.Values.Any(operation => operation.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("PeakRoad activation needs an existing ledger owner, current resources and a current clock.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "peak-road"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        var audit = before.FormationReceiptAudit!;
        store.Commit(data =>
        {
            // An empty secondary zone records owner 0; its earliest role becomes the owner once one exists (see Owner).
            var systemOwner = before.Accounts.Count == 0 ? 0UL : before.Accounts.Min(account => account.AccountId);
            var state = new PeakRoadActivation(PeakRoadRules.Version, PeakRoadRules.SourceSha256, expectedSha256, systemOwner,
                at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), "");
            data.PeakRoad = state with { Signature = Convert.ToHexString(Sign(data, state)) };
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-peak-road", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-peak-road", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-peak-road <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void Validate(SaveData data)
    {
        if (data.PeakRoad is not { } state)
        {
            if (data.Operations.Values.Any(ArenaService.IsPeakRoadReceipt))
                throw new InvalidDataException("PeakRoad receipts exist without explicit activation.");
            return;
        }
        if (data.FormationReceiptAudit is not { } audit || state.Version != PeakRoadRules.Version ||
            state.SourceSha256 != PeakRoadRules.SourceSha256 || !Hex(state.BeforeSaveSha256) ||
            state.AtMs <= 0 || state.SystemOwner != 0 && !data.Accounts.Any(account => account.AccountId == state.SystemOwner) ||
            state.PriorCount < 0 || state.PriorCount > audit.CurrentReceipts.Length ||
            state.PriorSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..state.PriorCount]) || !Hex(state.Signature) ||
            !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("PeakRoad activation differs from its original signed boundary.");
    }

    // Owner of the period open/close receipts. Zone 1 recorded its earliest role at activation. A secondary
    // zone activated while empty records 0 and uses its earliest role once one exists; role IDs only grow and
    // roles are never removed, so that owner is fixed from the first role on. No role yet: no period opens.
    internal static ulong? Owner(SaveData data)
    {
        if (data.PeakRoad is not { } activation) return null;
        if (activation.SystemOwner != 0) return activation.SystemOwner;
        return data.Accounts.Count == 0 ? null : data.Accounts.Min(account => account.AccountId);
    }

    internal static string EventKey(ulong owner, string period, string kind)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{PeakRoadRules.Version}/{period}/{kind}"));
        return owner.ToString(CultureInfo.InvariantCulture) + "/" + ArenaService.PeakRoadEventNamespace + "/" + Convert.ToHexString(bytes.AsSpan(0, 16));
    }

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static byte[] Sign(SaveData data, PeakRoadActivation state) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("PeakRoad requires an independent paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));
}

