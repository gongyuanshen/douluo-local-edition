using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GroupDupService
{
    public const string MatchVersion = "GD-match-v1";
    private const string MatchContractSha256 = "151697C9D6B39427707FA8B3D659A081106C258E1E4D9D272F30C64524559ED4";
    private const string TicketPrefix = "gd-ticket-";
    private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);

    internal static bool IsMatchTicketId(string id) => id.StartsWith(TicketPrefix, StringComparison.Ordinal) &&
        ulong.TryParse(id.AsSpan(TicketPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) &&
        sequence > 0 && id == TicketId(sequence);

    private static string TicketId(ulong sequence) => TicketPrefix + sequence.ToString(CultureInfo.InvariantCulture);
    private static bool IsMatchAction(string action) => action is "auto-match" or "cancel-match";

    internal static void ActivateMatch(SaveData data, string beforeSaveSha256, long at)
    {
        var group = RequireState(data);
        data.GroupDupMatch = new()
        {
            Version = MatchVersion, ContractSha256 = MatchContractSha256, BeforeSaveSha256 = beforeSaveSha256,
            BeforeGroupDupSequence = group.Sequence, BeforeGroupDupSha256 = DomainHash(group), ActivatedAtMs = at, Signature = ""
        };
        SealMatch(data);
    }

    private static byte[] MatchSignature(SaveData data, GroupDupMatchWorldState match) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("GroupDup match requires the paired save authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            match.Version, match.ContractSha256, match.BeforeSaveSha256, match.BeforeGroupDupSequence,
            match.BeforeGroupDupSha256, match.ActivatedAtMs, match.Tickets
        }));

    private static void SealMatch(SaveData data) =>
        data.GroupDupMatch!.Signature = Convert.ToHexString(MatchSignature(data, data.GroupDupMatch));

    private static string TicketsHash(Dictionary<ulong, GroupDupMatchTicket> tickets) =>
        FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(tickets.OrderBy(row => row.Key).ToArray()));

    private static long MatchDeadline(DateTimeOffset now)
    {
        var nextDay = now.ToOffset(BusinessOffset).Date.AddDays(1);
        return Math.Min(checked(now.ToUnixTimeMilliseconds() + RoomLifetimeMs), new DateTimeOffset(nextDay, BusinessOffset).ToUnixTimeMilliseconds());
    }

    private static void RemoveExpiredTickets(Dictionary<ulong, GroupDupMatchTicket> tickets, long at)
    {
        foreach (var id in tickets.Where(row => row.Value.ExpiresAtMs <= at).Select(row => row.Key).ToArray())
            tickets.Remove(id);
    }

    private static void EndTicket(Dictionary<ulong, GroupDupMatchTicket> tickets, ulong id, ExecuteGroupDupActionRequest request)
    {
        if (request.Action == "cancel-match")
        {
            if (!tickets.TryGetValue(id, out var ticket) || ticket.Id != request.RoomId)
                throw Reject(ResultCode.GroupDupStateChanged, "共战匹配票据已使用、到期或不属于本人。");
            tickets.Remove(id);
        }
        else if (request.Action is "create-room" or "battle-single" || request.Action == "respond-invite" && request.Accept)
            tickets.Remove(id);
    }

    private GroupDupMatchSeek MatchSeek(Dictionary<ulong, GroupDupMatchTicket> tickets,
        Dictionary<ulong, GroupDupPlayerRecord> players, ulong id, ExecuteGroupDupActionRequest request, ulong sequence,
        DateTimeOffset now, ulong[] online, FriendEnergyState? social, Func<ulong, GroupDupMatchCandidate> capture)
    {
        if (!online.Contains(id)) throw Reject(ResultCode.GroupDupStateChanged, "共战匹配需要当前真实在线角色。");
        if (tickets.TryGetValue(id, out var ticket))
        {
            if (request.RoomId != ticket.Id || request.StageId != ticket.StageId)
                throw Reject(ResultCode.GroupDupStateChanged, "角色已有匹配票据，续配需要同一票据和关卡。");
        }
        else
        {
            if (request.RoomId.Length != 0)
                throw Reject(ResultCode.GroupDupStateChanged, "共战匹配票据已使用、到期或不属于本人。");
            ticket = new(TicketId(sequence), request.StageId, now.ToUnixTimeMilliseconds(), MatchDeadline(now));
            tickets.Add(id, ticket);
        }

        var self = capture(id);
        var connected = online.ToHashSet();
        var candidates = tickets.Where(row => row.Key != id && row.Value.StageId == ticket.StageId &&
                connected.Contains(row.Key) && !IsBlocked(social, id, row.Key))
            .Select(row => (Ticket: row.Value, Player: capture(row.Key)))
            .OrderBy(row => PowerGap(self.CombatPower, row.Player.CombatPower))
            .ThenBy(row => row.Ticket.QueuedAtMs).ThenBy(row => row.Player.AccountId).ToArray();
        var sources = candidates.Select(row => row.Player).Prepend(self).ToArray();
        foreach (var source in sources)
        {
            var role = RoleSummary.Parser.ParseFrom(source.Role);
            var formation = FormationBaseline.Parser.ParseFrom(source.Formation);
            if (role.PlayerId != source.AccountId || role.Level < MinimumLevel ||
                formation.CombatPower != source.CombatPower ||
                (FormationHiddenWeaponPower.Read(formation)?.HiddenWeaponDefinitionId ?? 0) != source.HiddenWeapon)
                throw new InvalidDataException($"GroupDup matching source role or formation power differs for {source.AccountId}.");
            _ = RequireStage(players, ticket.StageId, source.AccountId, now);
        }
        if (candidates.Length == 0) return new(online, sources);

        var partner = candidates[0];
        var selfLeads = (ticket.QueuedAtMs, id).CompareTo((partner.Ticket.QueuedAtMs, partner.Player.AccountId)) < 0;
        var leader = selfLeads ? self : partner.Player;
        var member = selfLeads ? partner.Player : self;
        var chosen = DefaultChosen(
            MainSlots(FormationBaseline.Parser.ParseFrom(leader.Formation)), leader.HiddenWeapon != 0,
            MainSlots(FormationBaseline.Parser.ParseFrom(member.Formation)), member.HiddenWeapon != 0);
        var room = new GroupDupMatchRoom(RoomId(sequence), ticket.StageId, leader.AccountId, member.AccountId, MatchDeadline(now), chosen);
        tickets.Remove(leader.AccountId);
        tickets.Remove(member.AccountId);
        return new(online, sources, room);
    }

    private static string RoomId(ulong sequence) => "group-" + sequence.ToString(CultureInfo.InvariantCulture);
    private static ulong PowerGap(ulong a, ulong b) => a < b ? b - a : a - b;

    private static GroupDupMatchCandidate CaptureMatchRole(EnterWorldResponse world)
    {
        var role = world.Profile.Baseline.Role;
        var formation = world.Formation.Baseline;
        return new(role.PlayerId, formation.CombatPower, role.ToByteArray(), formation.ToByteArray(), BattleWeapon(world));
    }

    private static bool MatchHex(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static void ValidateMatchState(SaveData data, GroupDupWorldState group, GroupDupMatchWorldState match,
        (long At, string Hash)? boundary, string expectedTickets)
    {
        if (match.Version != MatchVersion || match.ContractSha256 != MatchContractSha256 ||
            !MatchHex(match.BeforeSaveSha256) || boundary is not { } prefix || prefix.At > match.ActivatedAtMs ||
            match.BeforeGroupDupSha256 != prefix.Hash || !MatchHex(match.Signature) ||
            !CryptographicOperations.FixedTimeEquals(MatchSignature(data, match), Convert.FromHexString(match.Signature)) ||
            expectedTickets != TicketsHash(match.Tickets))
            throw new InvalidDataException("GroupDup matching activation, exact prior domain or ticket signature differs.");

        var observed = DateTimeOffset.FromUnixTimeMilliseconds(group.ObservedAtMs);
        var accounts = data.Accounts.Where(account => account.World is not null).Select(account => account.AccountId).ToHashSet();
        foreach (var (id, ticket) in match.Tickets)
        {
            if (!accounts.Contains(id) || !IsMatchTicketId(ticket.Id) || ticket.StageId is 0 or > 140 ||
                ticket.QueuedAtMs < match.ActivatedAtMs || ticket.QueuedAtMs > group.ObservedAtMs ||
                ticket.ExpiresAtMs <= group.ObservedAtMs || ActiveRoom(group, id, observed).Value is not null)
                throw new InvalidDataException($"GroupDup matching ticket for {id} disagrees with its role, time or room.");
            var queued = DateTimeOffset.FromUnixTimeMilliseconds(ticket.QueuedAtMs);
            if (ticket.ExpiresAtMs != MatchDeadline(queued) || (ticket.StageId - 1) / 20 + 1 != Weekday(queued))
                throw new InvalidDataException($"GroupDup matching ticket for {id} has an invalid stage or expiry.");
        }
    }

    private void ReplayMatch(GroupDupWorldState group, Dictionary<ulong, GroupDupMatchTicket> tickets,
        Dictionary<ulong, GroupDupPlayerRecord> players, GroupDupReceipt receipt, ExecuteGroupDupActionRequest request,
        GroupDupMatchReceipt matching, FriendEnergyState? social)
    {
        if (matching.BeforeTicketsSha256 != TicketsHash(tickets))
            throw new InvalidDataException($"GroupDup matching source prefix differs at {receipt.Sequence}.");
        RemoveExpiredTickets(tickets, receipt.AtMs);
        if (matching.Seek is { } source)
        {
            if (!source.Online.SequenceEqual(source.Online.Distinct().Order()) ||
                source.OrderedSources.Select(row => row.AccountId).Distinct().Count() != source.OrderedSources.Length)
                throw new InvalidDataException($"GroupDup matching source has duplicate or unordered real roles at {receipt.Sequence}.");
            var roleById = source.OrderedSources.ToDictionary(row => row.AccountId);
            var at = DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs);
            var expected = MatchSeek(tickets, players, receipt.AccountId, request, receipt.Sequence, at, source.Online, social,
                id => roleById.TryGetValue(id, out var role) ? role :
                    throw new InvalidDataException($"GroupDup matching lacks eligible candidate {id} at {receipt.Sequence}."));
            if (!JsonSerializer.SerializeToUtf8Bytes(expected).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(source)) ||
                source.Room is { } room && group.Rooms.TryGetValue(room.Id, out var retained) &&
                (retained.Leader != room.Leader || retained.Stage != room.StageId || retained.ExpiresAtMs != room.ExpiresAtMs))
                throw new InvalidDataException($"GroupDup matching candidate order or real room differs at {receipt.Sequence}.");
        }
        EndTicket(tickets, receipt.AccountId, request);
        if (matching.AfterTicketsSha256 != TicketsHash(tickets))
            throw new InvalidDataException($"GroupDup matching transition does not replay at {receipt.Sequence}.");
    }
}
