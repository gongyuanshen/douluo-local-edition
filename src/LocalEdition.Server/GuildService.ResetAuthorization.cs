using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    private enum AuthorizationChangeKind { Join, Depart, Role, Dissolve }
    private readonly record struct AuthorizationChange(ulong Sequence, AuthorizationChangeKind Kind, ulong AccountId, ulong GuildId, GuildRole Role);
    private readonly record struct Authorization(ulong Guild, ulong Generation, GuildRole Role)
    {
        public static Authorization None => new(0, 1, GuildRole.Unspecified);
        public (GuildExpectation Membership, GuildRole Role) Result => (new(Guild, Generation), Role);

        public Authorization Apply(AuthorizationChange change) => change.Kind switch
        {
            AuthorizationChangeKind.Join => new(change.GuildId, checked(Generation + 1), change.Role),
            AuthorizationChangeKind.Depart or AuthorizationChangeKind.Dissolve => new(0, checked(Generation + 1), GuildRole.Unspecified),
            AuthorizationChangeKind.Role => this with { Role = change.Role },
            _ => throw new InvalidDataException("Unknown guild authorization transition.")
        };
    }

    private static void RequireAuthorizationPrefix(ulong guildNextSequence, ulong maxPrefix)
    {
        if (guildNextSequence == 0 || guildNextSequence > maxPrefix)
            throw new InvalidDataException("Guild authorization needs an exact protected organization prefix.");
    }

    private static IEnumerable<AuthorizationChange> AuthorizationChanges(SaveData data, ulong guildNextSequence)
    {
        var users = data.Operations.Values.Where(IsReceipt).Select(row => row.GuildReceipt!).Where(row => row.Sequence < guildNextSequence)
            .Select(r => (r.Sequence, User: (GuildReceipt?)r, Auto: (GuildAutoDissolveReceipt?)null));
        var autos = (data.Guilds!.AutoDissolveReceipts ?? []).Where(row => row.Sequence < guildNextSequence)
            .Select(a => (a.Sequence, User: (GuildReceipt?)null, Auto: (GuildAutoDissolveReceipt?)a));
        foreach (var step in users.Concat(autos).OrderBy(row => row.Sequence))
        {
            if (step.Auto is { } auto)
            {
                yield return new(auto.Sequence, AuthorizationChangeKind.Dissolve, 0, auto.GuildId, GuildRole.Unspecified);
                continue;
            }

            var r = step.User!;
            switch (r.Command)
            {
                case 18:
                    yield return new(r.Sequence, AuthorizationChangeKind.Join, r.AccountId, r.AfterMembership.GuildId, GuildRole.Leader);
                    break;
                case 23:
                    var review = ReviewGuildApplicationRequest.Parser.ParseFrom(r.Request);
                    if (review.Decision == GuildReviewDecision.Approve)
                        yield return new(r.Sequence, AuthorizationChangeKind.Join, review.ApplicantPlayerId, r.Expected.GuildId, GuildRole.Member);
                    break;
                case 24:
                    var change = ChangeGuildRoleRequest.Parser.ParseFrom(r.Request);
                    yield return new(r.Sequence, AuthorizationChangeKind.Role, change.TargetPlayerId, 0, change.TargetRole);
                    break;
                case 27:
                    yield return new(r.Sequence, AuthorizationChangeKind.Depart, r.AccountId, 0, GuildRole.Unspecified);
                    break;
                case 28:
                    yield return new(r.Sequence, AuthorizationChangeKind.Depart, GuildMemberCommandRequest.Parser.ParseFrom(r.Request).TargetPlayerId, 0, GuildRole.Unspecified);
                    break;
                case 29:
                    var successor = GuildMemberCommandRequest.Parser.ParseFrom(r.Request).TargetPlayerId;
                    yield return new(r.Sequence, AuthorizationChangeKind.Role, r.AccountId, 0, GuildRole.Member);
                    yield return new(r.Sequence, AuthorizationChangeKind.Role, successor, 0, GuildRole.Leader);
                    break;
                case 30:
                    yield return new(r.Sequence, AuthorizationChangeKind.Dissolve, 0, r.Expected.GuildId, GuildRole.Unspecified);
                    break;
                case 160:
                    var former = GuildMemberCommandRequest.Parser.ParseFrom(r.Request).TargetPlayerId;
                    yield return new(r.Sequence, AuthorizationChangeKind.Role, former, 0, GuildRole.Member);
                    yield return new(r.Sequence, AuthorizationChangeKind.Role, r.AccountId, 0, GuildRole.Leader);
                    break;
            }
        }
    }

    public static (GuildExpectation Membership, GuildRole Role) AuthorizationAt(SaveData data, ulong id, ulong guildNextSequence)
    {
        _ = Account(data, id);
        RequireAuthorizationPrefix(guildNextSequence, data.Guilds?.NextSequence ?? 0);
        var value = Authorization.None;
        foreach (var change in AuthorizationChanges(data, guildNextSequence))
            if (change.Kind == AuthorizationChangeKind.Dissolve ? value.Guild == change.GuildId : change.AccountId == id)
                value = value.Apply(change);
        return value.Result;
    }

    // One immutable snapshot per rank/settlement/validation, never cached across store operations.
    internal sealed class AuthorizationHistory
    {
        private readonly ulong _maxPrefix;
        private readonly HashSet<ulong> _roles;
        private readonly Dictionary<ulong, List<(ulong Sequence, Authorization Value)>> _changes = [];
        internal IEnumerable<ulong> RoleIds => _roles;

        internal AuthorizationHistory(SaveData data, ulong maxPrefix)
        {
            RequireAuthorizationPrefix(maxPrefix, data.Guilds?.NextSequence ?? 0);
            _maxPrefix = maxPrefix;
            _roles = data.Accounts.Where(row => row.World is not null).Select(row => row.AccountId).ToHashSet();
            var rosters = new Dictionary<ulong, HashSet<ulong>>();
            foreach (var change in AuthorizationChanges(data, maxPrefix))
            {
                if (change.Kind == AuthorizationChangeKind.Dissolve)
                {
                    if (change.GuildId == 0)
                        throw new InvalidDataException("Guild dissolution requires a protected guild identity.");
                    if (rosters.Remove(change.GuildId, out var departed))
                        foreach (var id in departed)
                            Apply(id, change);
                }
                else Apply(change.AccountId, change);
            }

            void Apply(ulong id, AuthorizationChange change)
            {
                if (!_changes.TryGetValue(id, out var rows))
                    _changes.Add(id, rows = []);
                var before = rows.Count == 0 ? Authorization.None : rows[^1].Value;
                var after = before.Apply(change);
                if (before.Guild != after.Guild)
                {
                    if (before.Guild != 0 && change.Kind != AuthorizationChangeKind.Dissolve)
                        rosters[before.Guild].Remove(id);
                    if (after.Guild != 0)
                    {
                        if (!rosters.TryGetValue(after.Guild, out var roster))
                            rosters.Add(after.Guild, roster = []);
                        roster.Add(id);
                    }
                }
                rows.Add((change.Sequence, after));
            }
        }

        internal (GuildExpectation Membership, GuildRole Role) At(ulong id, ulong guildNextSequence)
        {
            if (!_roles.Contains(id))
                throw Reject(ResultCode.RoleRequired, "Guild operations require an actual local role.");
            RequireAuthorizationPrefix(guildNextSequence, _maxPrefix);
            if (!_changes.TryGetValue(id, out var rows)) return Authorization.None.Result;
            var lo = 0;
            var hi = rows.Count;
            while (lo < hi)
            {
                var mid = lo + (hi - lo) / 2;
                if (rows[mid].Sequence < guildNextSequence) lo = mid + 1;
                else hi = mid;
            }
            return (lo == 0 ? Authorization.None : rows[lo - 1].Value).Result;
        }
    }
}
