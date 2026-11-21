using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record BeastDiscoveryReceipt(string RuleVersion, string SourceSha256, uint PlayerLevel,
    BeastDiscoveryAudit Audit, byte[]? Current, byte[]? Discovered);

public static class BeastDiscoveryEvidence
{
    public static BeastDiscoveryReceipt Create(uint level, BeastDiscoveryResult result) =>
        new(BeastCatalog.Version, BeastCatalog.ManifestSha256, level, result.Audit, result.Current, result.Discovered);

    // Source-dependent checks run at the configured application/transaction boundary.
    // LocalStore's format validator deliberately has no implicit catalog-directory lookup.
    public static void ValidateSource(OperationRecord operation, ushort command, ulong owner, BeastCatalog catalog)
    {
        Validate(operation, command);
        var receipt = operation.BeastDiscovery;
        if (receipt?.Current is null) return;
        using var json = JsonDocument.Parse(receipt.Current);
        var invasion = json.RootElement;
        var id = invasion.GetProperty("definition_id").GetUInt32();
        if (!catalog.Invasions.TryGetValue(id, out var definition))
            throw new InvalidDataException("Frozen beast discovery contains an unpublished definition.");
        var level = invasion.GetProperty("monster_level").GetUInt32();
        if (invasion.GetProperty("owner_player_id").GetString() != owner.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            invasion.GetProperty("color").GetUInt32() != definition.Quality ||
            invasion.GetProperty("formation_id").GetUInt32() != definition.FormationId ||
            invasion.GetProperty("icon_id").GetUInt32() != definition.IconId ||
            invasion.GetProperty("name").GetString() != definition.Name || level < definition.MinimumPlayerLevel || level > 180)
            throw new InvalidDataException("Frozen beast discovery owner, level or identity differs from its published source.");
        var maximum = catalog.CreateEnemies(id, level).Aggregate(0uL, (sum, actor) => checked(sum + actor.Hero.Health));
        if (invasion.GetProperty("maximum_hp").GetUInt64() != maximum || invasion.GetProperty("current_hp").GetUInt64() > maximum)
            throw new InvalidDataException("Frozen beast discovery HP differs from its source formation and frozen level.");
        if (receipt.Audit.Outcome != "created") return;
        var sample = receipt.Audit.Draws[1];
        var selected = catalog.SelectDefinition(receipt.PlayerLevel, upper =>
        {
            if (upper != sample.UpperBound)
                throw new InvalidDataException("Frozen beast template sampling interval differs from the complete source weights.");
            return sample.Value;
        });
        if (selected.Id != id || level != receipt.PlayerLevel || invasion.GetProperty("current_hp").GetUInt64() != maximum)
            throw new InvalidDataException("Frozen beast template sample differs from the actual new invasion.");
    }

    public static void Validate(OperationRecord operation, ushort command)
    {
        if (operation.ReceiptFormat == DungeonService.PrivilegeSweepFormat)
        {
            DungeonService.ValidatePrivilegeSweepOperation(operation, command, null);
            return;
        }
        var supported = command == (ushort)CommandId.StartDungeonBattle || command == (ushort)CommandId.AdvanceDungeonSweep;
        if (!supported)
        {
            if (operation.BeastDiscovery is not null)
                throw new InvalidDataException("Beast discovery evidence is attached to a different command.");
            return;
        }
        try
        {
            using var json = JsonDocument.Parse(operation.Response);
            var saved = json.RootElement;
            var declared = saved.TryGetProperty("BeastDiscoveryRuleVersion", out var version) ? version.GetString() : null;
            var wire = saved.GetProperty("Response").GetBytesFromBase64();
            byte[] discovered;
            byte[]? current = null;
            bool won;
            if (command == (ushort)CommandId.StartDungeonBattle)
            {
                var battle = BattleResult.Parser.ParseFrom(wire);
                discovered = DungeonBattleCommit.Parser.ParseFrom(battle.StateOps).DiscoveredLargePveInvasionJson.ToByteArray();
                won = battle.Settlement.Completion == BattleCompletionReason.Victory;
            }
            else
            {
                var sweep = AdvanceDungeonSweepResponse.Parser.ParseFrom(wire);
                if (sweep.Runs.Count != 1) throw new InvalidDataException("Beast discovery requires one committed native sweep run.");
                discovered = sweep.Runs[0].DiscoveredLargePveInvasionJson.ToByteArray();
                current = sweep.Runs[0].LargePveInvasionJson.ToByteArray();
                won = true;
            }
            // Historical frozen operations had neither this declaration nor discovery data.
            if (declared is null && operation.BeastDiscovery is null && discovered.Length == 0 && (current is null || current.Length == 0)) return;
            var receipt = operation.BeastDiscovery;
            if (declared != BeastCatalog.Version || receipt is null || receipt.RuleVersion != BeastCatalog.Version ||
                receipt.SourceSha256 != BeastCatalog.ManifestSha256 || receipt.PlayerLevel is < 1 or > 180 ||
                receipt.Audit is null || receipt.Audit.Draws is null || receipt.Audit.Won != won ||
                receipt.Audit.Eligible != (won && receipt.PlayerLevel >= 35) ||
                !discovered.AsSpan().SequenceEqual(receipt.Discovered ?? []) ||
                current is not null && !current.AsSpan().SequenceEqual(receipt.Current ?? []))
                throw new InvalidDataException("Beast discovery lost its frozen source, outcome or actual protocol data.");
            var audit = receipt.Audit;
            if (!audit.Eligible)
            {
                if (audit.Outcome != "ineligible" || audit.Draws.Count != 0 || receipt.Current is not null || receipt.Discovered is not null)
                    throw new InvalidDataException("An ineligible dungeon run has invented beast discovery data.");
                return;
            }
            if (audit.Draws.Count is < 1 or > 2 || audit.Draws[0].Kind != "discovery" || audit.Draws[0].UpperBound != 10000 ||
                audit.Draws.Any(draw => draw.UpperBound <= 0 || draw.Value < 0 || draw.Value >= draw.UpperBound))
                throw new InvalidDataException("Beast discovery sampling evidence is incomplete or outside its weighted interval.");
            var created = audit.Outcome == "created";
            if (created ? audit.Draws.Count != 2 || audit.Draws[0].Value >= 1500 || audit.Draws[1].Kind != "template" ||
                    receipt.Current is null || receipt.Discovered is null || !receipt.Current.AsSpan().SequenceEqual(receipt.Discovered)
                : audit.Draws.Count != 1 || receipt.Discovered is not null ||
                    (audit.Outcome == "existing-live-invasion" ? receipt.Current is null :
                     audit.Outcome != "not-discovered" || receipt.Current is not null || audit.Draws[0].Value < 1500))
                throw new InvalidDataException("Beast discovery outcome disagrees with its paid-run random draws and frozen invasion.");
            if (receipt.Current is not null)
            {
                using var invasion = JsonDocument.Parse(receipt.Current);
                if (invasion.RootElement.GetProperty("current_hp").GetInt64() <= 0 || invasion.RootElement.GetProperty("defeated").GetBoolean() ||
                    created && invasion.RootElement.GetProperty("monster_level").GetUInt32() != receipt.PlayerLevel)
                    throw new InvalidDataException("Beast discovery contains a defeated invasion or a different frozen generation level.");
            }
        }
        catch (Exception error) when (error is JsonException or InvalidProtocolBufferException or KeyNotFoundException or FormatException)
        { throw new InvalidDataException("Committed beast discovery has malformed source evidence or native protocol data.", error); }
    }
}
