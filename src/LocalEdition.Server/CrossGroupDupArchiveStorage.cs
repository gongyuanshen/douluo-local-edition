using System.Text;
using System.Text.Json;
using DLHH.Protocol.GroupDup.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record CrossGroupDupArchiveSegment(string Sha256, int Count);

internal sealed class CrossGroupDupArchiveStorage
{
    private const string Version = "cross-groupdup-cold-v1";
    internal const int Schema = 2;

    // The signed shared root pins each immutable segment. Operations and home receipts stay in place.
    internal sealed record AckKeys(string Leader, string Member);
    internal sealed record Entry(string RoomId, CrossGroupDupRoomRecord Room, CrossGroupDupBattleRecord Battle, AckKeys Acknowledgements);
    private sealed record Segment(string Version, string CrossStoreIdentity, Entry[] Entries);
    private readonly Dictionary<string, Entry> _rooms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> _battles = new(StringComparer.Ordinal);

    internal IEnumerable<Entry> Entries => _rooms.Values;
    internal Entry? Room(string id) => _rooms.GetValueOrDefault(id);
    internal Entry? Battle(string key) => _battles.GetValueOrDefault(key);

    internal static void ValidateHeader(CrossSaveData data)
    {
        if (data.SchemaVersion == 1 && data.GroupDupArchive is null) return;
        if (data.SchemaVersion != Schema || data.GroupDupArchive is not { Length: > 0 } pins || data.GroupDup is null ||
            pins.Any(pin => pin is null || pin.Count <= 0 || pin.Sha256 is not { Length: 64 } ||
                !pin.Sha256.All(c => char.IsAsciiHexDigit(c) && !char.IsAsciiLetterLower(c))) ||
            pins.Select(pin => pin.Sha256).Distinct(StringComparer.Ordinal).Count() != pins.Length)
            throw new InvalidDataException("Invalid cross-groupdup archive storage header.");
    }

    internal static IEnumerable<string> Files(string sharedPath, CrossSaveData data) =>
        (data.GroupDupArchive ?? []).Select(pin => SegmentPath(sharedPath, pin.Sha256));

    private static string SegmentPath(string sharedPath, string sha) =>
        Path.Combine(Path.GetDirectoryName(sharedPath)!, $"cross-groupdup-{sha}.cold.json");

    private static byte[] ReadPinned(string path, string sha)
    {
        var bytes = File.ReadAllBytes(path);
        if (FormationReceiptPolicy.Hash(bytes) != sha)
            throw new InvalidDataException("Cross-groupdup cold segment digest mismatch: " + Path.GetFileName(path));
        return bytes;
    }

    internal static void VerifyFiles(string sharedPath, CrossSaveData data)
    {
        foreach (var pin in data.GroupDupArchive ?? [])
        {
            var path = SegmentPath(sharedPath, pin.Sha256);
            using var file = File.OpenRead(path);
            if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)) != pin.Sha256)
                throw new InvalidDataException("Cross-groupdup cold segment digest mismatch: " + Path.GetFileName(path));
        }
    }

    internal static CrossGroupDupArchiveStorage Read(string sharedPath, CrossSaveData data)
    {
        ValidateHeader(data);
        var result = new CrossGroupDupArchiveStorage();
        if (data.GroupDupArchive is not { } pins) return result;
        var invites = data.GroupDup!.Invites.Values.Select(invite => invite.RoomId).ToHashSet(StringComparer.Ordinal);
        var hotBattleLinks = data.GroupDup.Rooms.Values.Select(room => room.BattleOperation).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var acknowledgements = new AcceptedAcknowledgements(data);
        foreach (var pin in pins)
        {
            var bytes = ReadPinned(SegmentPath(sharedPath, pin.Sha256), pin.Sha256);
            var segment = JsonSerializer.Deserialize<Segment>(bytes);
            if (segment is null || segment.Version != Version || segment.CrossStoreIdentity != data.CrossStoreIdentity ||
                segment.Entries is null || segment.Entries.Length != pin.Count)
                throw new InvalidDataException("Cross-groupdup cold segment identity or count mismatch.");
            foreach (var row in segment.Entries)
            {
                ValidateEntry(data, row, invites, hotBattleLinks);
                if (row.Acknowledgements is null || acknowledgements.Find(row.RoomId, row.Room, row.Battle) != row.Acknowledgements)
                    throw new InvalidDataException("Cold cross-groupdup room lacks both exact original leave-room acknowledgements: " + row.RoomId);
                if (!result._rooms.TryAdd(row.RoomId, row) || !result._battles.TryAdd(row.Battle.CrossOperationKey, row))
                    throw new InvalidDataException("Cross-groupdup cold history repeats a room or battle.");
            }
        }
        return result;
    }

    internal static int Extract(string sharedPath, CrossSaveData data)
    {
        var state = data.GroupDup ?? throw new InvalidDataException("Cross-groupdup archive requires the activated feature.");
        var rows = new List<Entry>();
        var acknowledgements = new AcceptedAcknowledgements(data);
        foreach (var (roomId, room) in state.Rooms)
        {
            if (room.BattleOperation is not { } battleKey || room.Leader == room.Member ||
                !room.Acknowledged.SetEquals([room.Leader, room.Member]) ||
                !state.Battles.TryGetValue(battleKey, out var battle) ||
                acknowledgements.Find(roomId, room, battle) is not { } proof) continue;
            rows.Add(new(roomId, room, battle, proof));
        }
        if (rows.Count == 0) return 0;
        foreach (var row in rows)
        {
            state.Rooms.Remove(row.RoomId);
            if (!state.Battles.Remove(row.Battle.CrossOperationKey))
                throw new InvalidDataException("A cross-groupdup battle was attached to two rooms.");
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Segment(Version, data.CrossStoreIdentity, rows.ToArray()));
        var sha = FormationReceiptPolicy.Hash(bytes);
        var path = SegmentPath(sharedPath, sha);
        if (data.GroupDupArchive?.Any(pin => pin.Sha256 == sha) == true)
            throw new InvalidDataException("New cross-groupdup archive overlaps an already referenced cold segment.");
        if (!File.Exists(path))
        {
            if (OperatingSystem.IsWindows()) StoreSnapshotWrite.PublishDurableCreate(path, stream => stream.Write(bytes), Verify);
            else StoreSnapshotWrite.Publish(path, create: true, stream => stream.Write(bytes));
        }
        else if (OperatingSystem.IsWindows())
            StoreSnapshotWrite.RepublishUnreferenced(path, Verify);
        _ = ReadPinned(path, sha);
        data.SchemaVersion = Schema;
        data.GroupDupArchive = [.. data.GroupDupArchive ?? [], new(sha, rows.Count)];
        return rows.Count;

        void Verify(FileStream file)
        {
            if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)) != sha)
                throw new InvalidDataException("Cross-groupdup cold segment digest mismatch: " + Path.GetFileName(path));
        }
    }

    private sealed record AckPayload(string schema, ulong sequence, ulong actor, uint actor_zone, string action,
        string request_sha256, string request_base64);
    private sealed record Ack(string Key, ulong Sequence, uint Zone, long AtMs, int Position);

    private sealed class AcceptedAcknowledgements
    {
        private readonly Dictionary<string, int> _positions = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Room, ulong Actor), List<Ack>> _byRoomActor = [];

        internal AcceptedAcknowledgements(CrossSaveData data)
        {
            var position = 0;
            foreach (var (key, operation) in data.Operations)
            {
                position++;
                if (operation.Feature != CrossGroupDupService.MirrorFeature || operation.RuleVersion != CrossGroupDupService.Version) continue;
                _positions.Add(key, position);
                if (!TryRead(operation, data.GroupDup!, position, out var accepted)) continue;
                var (room, actor, ack) = accepted;
                if (!_byRoomActor.TryGetValue((room, actor), out var matches)) _byRoomActor.Add((room, actor), matches = []);
                matches.Add(ack);
            }
        }

        internal AckKeys? Find(string roomId, CrossGroupDupRoomRecord room, CrossGroupDupBattleRecord battle)
        {
            if (!_positions.TryGetValue(battle.CrossOperationKey, out int battlePosition)) return null;
            var leader = FindUnique(room.Leader, room.LeaderZoneId);
            var member = FindUnique(room.Member, room.MemberZoneId);
            if (leader is null || member is null || leader.Key == member.Key || leader.Sequence == member.Sequence) return null;
            var (first, last) = leader.Position < member.Position ? (leader, member) : (member, leader);
            return first.Sequence < last.Sequence && first.AtMs <= last.AtMs ? new(leader.Key, member.Key) : null;

            Ack? FindUnique(ulong actor, uint zone)
            {
                if (!_byRoomActor.TryGetValue((roomId, actor), out var entries)) return null;
                Ack? match = null;
                foreach (var ack in entries)
                {
                    if (ack.Position <= battlePosition || ack.Sequence <= battle.CrossSequence || ack.AtMs < battle.AtMs ||
                        ack.Zone != zone) continue;
                    if (match is not null) return null;
                    match = ack;
                }
                return match;
            }
        }

        private static bool TryRead(CrossOperationRecord operation, CrossGroupDupState state, int position,
            out (string Room, ulong Actor, Ack Ack) accepted)
        {
            accepted = default;
            // Successful ordinary operations store their canonical request, not response bytes.
            // After the battle, a persisted leave is the ACK: open-room leaves are earlier,
            // and repeated ACKs return without recording an operation.
            if (!operation.Payload.AsSpan().StartsWith("{\"schema\":\"cross-groupdup-op-v1\","u8)) return false;
            try
            {
                var payload = JsonSerializer.Deserialize<AckPayload>(operation.Payload);
                if (payload is null || payload.schema != "cross-groupdup-op-v1" || payload.action != "leave-room" ||
                    payload.sequence == 0 || payload.sequence > state.Sequence || operation.CommittedAtMs > state.ObservedAtMs ||
                    !CrossRoleKey.TryDecode(payload.actor, out uint zone, out _, out _) || zone != payload.actor_zone ||
                    payload.request_base64 is not { Length: > 0 } ||
                    !operation.Payload.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(payload))) return false;
                byte[] raw = Convert.FromBase64String(payload.request_base64);
                if (Convert.ToBase64String(raw) != payload.request_base64 || FormationReceiptPolicy.Hash(raw) != payload.request_sha256) return false;
                var request = ExecuteGroupDupActionRequest.Parser.ParseFrom(raw);
                if (request.Action != payload.action || !raw.AsSpan().SequenceEqual(request.ToByteArray())) return false;
                GroupDupService.ValidateRequestStatic(request);
                if (operation.Key != CrossGroupDupService.CrossOpKey(payload.actor, request.OperationId)) return false;
                accepted = (request.RoomId, payload.actor, new(operation.Key, payload.sequence, zone, operation.CommittedAtMs, position));
                return true;
            }
            // A signed legacy row may use unsupported evidence. It never authorizes moving a hot room;
            // an already pinned cold row without the two recognized original events still rejects.
            catch (Exception error) when (error is JsonException or FormatException or InvalidProtocolBufferException or CommandRejectedException)
            {
                return false;
            }
        }
    }

    private static void ValidateEntry(CrossSaveData data, Entry row, HashSet<string> invites, HashSet<string> hotBattleLinks)
    {
        var state = data.GroupDup!;
        if (row is null || row.Room is not { } room || row.Battle is not { } battle || string.IsNullOrWhiteSpace(row.RoomId) ||
            string.IsNullOrWhiteSpace(battle.CrossOperationKey) || room.BattleOperation != battle.CrossOperationKey ||
            !data.Operations.TryGetValue(battle.CrossOperationKey, out var op) ||
            state.Rooms.ContainsKey(row.RoomId) || state.Battles.ContainsKey(battle.CrossOperationKey) ||
            invites.Contains(row.RoomId) || hotBattleLinks.Contains(battle.CrossOperationKey) ||
            room.Leader == 0 || room.Member == 0 || room.Leader == room.Member ||
            !CrossRoleKey.TryDecode(room.Leader, out var leaderZone, out _, out _) || leaderZone != room.LeaderZoneId ||
            !CrossRoleKey.TryDecode(room.Member, out var memberZone, out _, out _) || memberZone != room.MemberZoneId ||
            room.Acknowledged is null || !room.Acknowledged.SetEquals([room.Leader, room.Member]) ||
            battle.Participants is null || !room.Acknowledged.SetEquals(battle.Participants.Keys) ||
            battle.HomeMirrorKeys is null || !room.Acknowledged.SetEquals(battle.HomeMirrorKeys.Keys) ||
            battle.RoomId != row.RoomId || battle.StageId != room.Stage || battle.Leader != room.Leader || battle.Member != room.Member ||
            battle.LeaderZoneId != leaderZone || battle.MemberZoneId != memberZone ||
            battle.CrossSequence == 0 || battle.CrossSequence > state.Sequence || battle.AtMs != op.CommittedAtMs ||
            op.Feature != CrossGroupDupService.MirrorFeature || op.RuleVersion != CrossGroupDupService.Version)
            throw new InvalidDataException("Cross-groupdup cold history differs from the signed room, operation or participant bindings.");

        using var doc = JsonDocument.Parse(op.Payload);
        var root = doc.RootElement;
        if (root.GetProperty("schema").GetString() != "cross-groupdup-battle-v1" ||
            root.GetProperty("room_id").GetString() != row.RoomId ||
            root.GetProperty("sequence").GetUInt64() != battle.CrossSequence ||
            root.GetProperty("stage_id").GetUInt32() != battle.StageId ||
            root.GetProperty("leader").GetUInt64() != battle.Leader || root.GetProperty("leader_zone").GetUInt32() != leaderZone ||
            root.GetProperty("member").GetUInt64() != battle.Member || root.GetProperty("member_zone").GetUInt32() != memberZone ||
            root.GetProperty("battle_sha256").GetString() != FormationReceiptPolicy.Hash(battle.BattleBytes) ||
            !JsonSerializer.SerializeToUtf8Bytes(battle.Participants).AsSpan()
                .SequenceEqual(Encoding.UTF8.GetBytes(root.GetProperty("participants").GetRawText())))
            throw new InvalidDataException("Cross-groupdup cold battle differs from the signed battle operation.");
    }
}
