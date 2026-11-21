using System.Text.Json;
using DLHH.Protocol.Dungeon.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenSweepStrongEnemyProjection(ulong AccountId, uint Index, string Outcome, ulong InvasionId, long AtMs, byte[] AfterInvasion);

public static partial class ForbiddenProtocol
{
    public const int SweepStrongEnemyField = 19006;
    public static DungeonSweepRunResult WithSweepStrongEnemy(DungeonSweepRunResult run, ulong accountId, long atMs, string outcome, ulong invasionId, byte[] afterInvasion)
    {
        if (DungeonSweepRunResult.Descriptor.FindFieldByNumber(SweepStrongEnemyField) is not null)
            throw new InvalidDataException("Sweep-beast source extension collides with an original compiled field.");
        var (plain, old, count) = Separate(run.ToByteArray(), false, SweepStrongEnemyField);
        if (count != 0) _ = DecodeSweepStrongEnemy(old!, run);
        using var body = new MemoryStream();
        using (var output = new CodedOutputStream(body, true))
        {
            WriteString(output, 1, "forbidden-sweep-auto-strong-v1"); WriteString(output, 2, BeastCatalog.ManifestSha256); WriteNumber(output, 3, accountId);
            WriteNumber(output, 4, run.Index); WriteString(output, 5, outcome); WriteNumber(output, 6, invasionId); WriteNumber(output, 7, checked((ulong)atMs));
            WriteString(output, 8, BeastService.SweepAttackPolicy); output.WriteTag(9, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(afterInvasion)); output.Flush();
        }
        using var stream = new MemoryStream(); stream.Write(plain);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(SweepStrongEnemyField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(body.ToArray())); output.Flush(); }
        var result = DungeonSweepRunResult.Parser.ParseFrom(stream.ToArray()); _ = SweepStrongEnemyProjection(result); return result;
    }
    public static ForbiddenSweepStrongEnemyProjection SweepStrongEnemyProjection(DungeonSweepRunResult run)
    {
        var (_, bytes, count) = Separate(run.ToByteArray(), false, SweepStrongEnemyField);
        if (count != 1) throw new InvalidDataException("Privilege sweep run lacks its explicit actual beast execution/skip identity.");
        return DecodeSweepStrongEnemy(bytes!, run);
    }
    private static ForbiddenSweepStrongEnemyProjection DecodeSweepStrongEnemy(byte[] bytes, DungeonSweepRunResult run)
    {
        using var input = new CodedInputStream(bytes); uint seen = 0, index = 0, tag; ulong account = 0, invasion = 0, time = 0;
        string? version = null, source = null, outcome = null, policy = null; byte[]? after = null;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag); var wire = field is 3 or 4 or 6 or 7 ? WireFormat.WireType.Varint : WireFormat.WireType.LengthDelimited;
            if (field is < 1 or > 9 || (seen & (1u << field)) != 0 || WireFormat.GetTagWireType(tag) != wire)
                throw new InvalidDataException("Sweep-beast source extension contains an unknown, repeated or wrong-type field.");
            seen |= 1u << field;
            switch (field)
            {
                case 1: version = input.ReadString(); break; case 2: source = input.ReadString(); break; case 3: account = input.ReadUInt64(); break;
                case 4: index = input.ReadUInt32(); break; case 5: outcome = input.ReadString(); break; case 6: invasion = input.ReadUInt64(); break;
                case 7: time = input.ReadUInt64(); break; case 8: policy = input.ReadString(); break; case 9: after = input.ReadBytes().ToByteArray(); break;
            }
        }
        if (seen != 1022 || version != "forbidden-sweep-auto-strong-v1" || source != BeastCatalog.ManifestSha256 || policy != BeastService.SweepAttackPolicy ||
            account is 0 or > long.MaxValue || index == 0 || index != run.Index || time is 0 or > long.MaxValue ||
            outcome is not ("disabled" or "no-owned-live" or "no-attempts" or "attacked") || after is null ||
            (outcome is "attacked" or "no-attempts") != (invasion != 0) || (outcome == "attacked") != (run.StrongEnemy is not null) ||
            (invasion == 0) != (after.Length == 0) || run.StrongEnemy is not null && run.StrongEnemy.Cost != 1)
            throw new InvalidDataException("Sweep-beast source execution/skip, actualowner/time/run and1normal-attempt contract differ.");
        if (invasion != 0)
        {
            using var json = JsonDocument.Parse(after); var card = json.RootElement;
            if (card.GetProperty("id").GetString() != invasion.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                card.GetProperty("owner_player_id").GetString() != account.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                card.GetProperty("current_hp").GetUInt64() > card.GetProperty("maximum_hp").GetUInt64() ||
                run.StrongEnemy is not null && card.GetProperty("defeated").GetBoolean() != run.StrongEnemy.Defeated)
                throw new InvalidDataException("Sweep-beast actual after-card has another invasion/owner/HP or defeat outcome.");
        }
        return new(account, index, outcome, invasion, checked((long)time), after);
    }
}
