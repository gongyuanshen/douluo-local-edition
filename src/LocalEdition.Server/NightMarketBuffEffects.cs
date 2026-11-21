using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record NightMarketBuffExpiry(uint DefinitionId, long ExpiresAtMs);
public sealed record NightMarketBuffState(string Version, string SourceSha256, ulong AccountId,
    ulong Sequence, long EvaluatedAtMs, NightMarketBuffExpiry[] Buffs);

public static class NightMarketBuffEffects
{
    public const int Field = 50002;

    public static NightMarketBuffState? Read(EnterWorldResponse world)
    {
        var (_, payload) = Separate(world.Formation.Baseline);
        if (payload is null) return null;
        NightMarketBuffState state;
        try { state = JsonSerializer.Deserialize<NightMarketBuffState>(payload) ?? throw Invalid(); }
        catch (JsonException error) { throw new InvalidDataException("Night-market buff marker has invalid JSON.", error); }
        Validate(state);
        if (state.AccountId != world.Profile.Baseline.Role.PlayerId || !payload.AsSpan().SequenceEqual(Payload(state))) throw Invalid();
        return state;
    }

    public static void Bind(EnterWorldResponse world, NightMarketBuffState state)
    {
        Validate(state);
        if (state.AccountId != world.Profile.Baseline.Role.PlayerId) throw Invalid();
        _ = Read(world);
        var formation = world.Formation.Baseline;
        var (clean, _) = Separate(formation);
        var rebuilt = FormationBaseline.Parser.ParseFrom(clean);
        // Callers retain roster references across a shared formation recomputation.
        rebuilt.Formations.Clear(); rebuilt.Formations.Add(formation.Formations);
        rebuilt.Heroes.Clear(); rebuilt.Heroes.Add(formation.Heroes);
        using var bytes = new MemoryStream();
        using (var output = new CodedOutputStream(bytes, true))
        { output.WriteTag(Field, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(Payload(state))); output.Flush(); }
        rebuilt.MergeFrom(bytes.ToArray());
        world.Formation.Baseline = rebuilt;
    }

    public static void Evaluate(EnterWorldResponse world, DateTimeOffset acceptedAt)
    {
        var state = Read(world);
        if (state is null) return;
        var at = acceptedAt.ToUnixTimeMilliseconds();
        if (at < state.EvaluatedAtMs) throw new InvalidDataException("Night-market buff evaluation moved behind its exact frozen clock.");
        if (at != state.EvaluatedAtMs) Bind(world, state with { EvaluatedAtMs = at });
    }

    public static NightMarketBuffState? Freeze(EnterWorldResponse world, DateTimeOffset acceptedAt)
    {
        Evaluate(world, acceptedAt);
        var state = Read(world);
        return state is null ? null : state with { Buffs = [.. state.Buffs] };
    }

    public static NightMarketBuffExpiry[] Active(NightMarketBuffState state, long atMs)
    {
        Validate(state);
        if (atMs <= 0) throw Invalid();
        return state.Buffs.Where(row => row.ExpiresAtMs > atMs).ToArray();
    }

    public static IReadOnlyDictionary<string, decimal> Attributes(NightMarketBuffState? state, HeroSummary hero, IReadOnlySet<ulong> primary)
    {
        if (state is null || !primary.Contains(hero.HeroInstanceId) || PartnerCatalog.IsExperienceMaterialDefinition(hero.HeroDefinitionId)) return new Dictionary<string, decimal>();
        return Active(state, state.EvaluatedAtMs).SelectMany(row => NightMarketBuffCatalog.Shared.Buffs[row.DefinitionId].Attributes)
            .GroupBy(row => row.Key).ToDictionary(group => group.Key, group => group.Sum(row => row.Value));
    }

    public static byte[] Payload(NightMarketBuffState state)
    { Validate(state); return JsonSerializer.SerializeToUtf8Bytes(state); }

    public static void Validate(NightMarketBuffState state)
    {
        if (state.Version != NightMarketBuffCatalog.Version || state.SourceSha256 != NightMarketBuffCatalog.SourceSha256 ||
            state.AccountId == 0 || state.Sequence == 0 || state.EvaluatedAtMs <= 0 || state.Buffs is not { Length: >= 1 and <= 6 } ||
            state.Buffs.Any(row => row is null || row.ExpiresAtMs <= 0 || !NightMarketBuffCatalog.Shared.Buffs.ContainsKey(row.DefinitionId)) ||
            !state.Buffs.Select(row => row.DefinitionId).SequenceEqual(state.Buffs.Select(row => row.DefinitionId).Distinct().Order())) throw Invalid();
    }

    public static NightMarketBuffState? AtSignedPrefix(SaveData data, ulong owner, string? boundaryKey, DateTimeOffset acceptedAt)
    {
        var audit = data.FormationReceiptAudit ?? throw new InvalidDataException("Buff battle source requires the actual signed receipt registry.");
        if (boundaryKey is not null && !audit.CurrentReceipts.Any(row => row.OperationKey == boundaryKey))
            throw new InvalidDataException("Buff battle source has no exact signed operation boundary.");
        var at = acceptedAt.ToUnixTimeMilliseconds();
        NightMarketBuffState? state = null;
        foreach (var entry in audit.CurrentReceipts.TakeWhile(row => row.OperationKey != boundaryKey))
        {
            if (entry.AccountId != owner || entry.Command != 179) continue;
            var operation = data.Operations[entry.OperationKey];
            if (!NightMarketBuffService.IsReceipt(operation)) continue;
            if (FormationReceiptPolicy.RecordHash(operation) != entry.RecordSha256 || operation.CommittedAtMs > at)
                throw new InvalidDataException("Buff battle source includes a changed or future signed receipt.");
            NightMarketBuffService.ValidateOperation(operation, entry.OperationKey, 179);
            var fact = operation.NightMarketBuffTransaction!;
            var account = NightMarketBuffService.Before(fact);
            var previous = Read(WorldService.ReadSavedWorld(account));
            if (account.AccountId != owner || !SameTimeline(previous, state) || previous is not null && previous.EvaluatedAtMs > operation.CommittedAtMs)
                throw new InvalidDataException("Buff battle source changed its real signed BeforeAccount predecessor.");
            var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (response.ActionKind != ActivityActionKind.NightMarketUseBuff) continue;
            var rows = previous?.Buffs.ToDictionary(row => row.DefinitionId) ?? new Dictionary<uint, NightMarketBuffExpiry>();
            var end = checked(Math.Max(operation.CommittedAtMs, rows.GetValueOrDefault(response.ActionId)?.ExpiresAtMs ?? operation.CommittedAtMs) +
                checked((long)fact.Quantity * NightMarketBuffCatalog.Shared.Buffs[response.ActionId].DurationSeconds * 1000));
            rows[response.ActionId] = new(response.ActionId, end);
            state = new(NightMarketBuffCatalog.Version, NightMarketBuffCatalog.SourceSha256, owner,
                checked((previous?.Sequence ?? 0) + 1), operation.CommittedAtMs, rows.Values.OrderBy(row => row.DefinitionId).ToArray());
        }
        return state is null ? null : state with { EvaluatedAtMs = at };
    }

    public static void ValidateFrozenPrefix(SaveData data, string boundaryKey, ulong owner, DateTimeOffset acceptedAt, IEnumerable<DungeonBattleActorSnapshot> actors)
    {
        var expected = AtSignedPrefix(data, owner, boundaryKey, acceptedAt);
        foreach (var actor in actors.Where(row => row.HiddenWeapon is null))
            if (!JsonSerializer.SerializeToUtf8Bytes(expected).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(actor.NightMarketBuffs)))
                throw new InvalidDataException("Frozen battle actor Buff context differs from its exact owner's original signed179 prefix.");
    }

    private static bool SameTimeline(NightMarketBuffState? a, NightMarketBuffState? b) => a is null ? b is null : b is not null &&
        a.Version == b.Version && a.SourceSha256 == b.SourceSha256 && a.AccountId == b.AccountId && a.Sequence == b.Sequence && a.Buffs.SequenceEqual(b.Buffs);

    private static (byte[] Clean, byte[]? Payload) Separate(FormationBaseline formation)
    {
        var bytes = formation.ToByteArray(); using var input = new CodedInputStream(bytes); using var clean = new MemoryStream(); byte[]? payload = null;
        while (!input.IsAtEnd)
        {
            var start = input.Position; var tag = input.ReadTag();
            if (WireFormat.GetTagFieldNumber(tag) == Field)
            {
                if (tag != WireFormat.MakeTag(Field, WireFormat.WireType.LengthDelimited) || payload is not null) throw Invalid();
                payload = input.ReadBytes().ToByteArray();
            }
            else { input.SkipLastField(); clean.Write(bytes, checked((int)start), checked((int)(input.Position - start))); }
        }
        return (clean.ToArray(), payload);
    }

    private static InvalidDataException Invalid() => new("Night-market buffs require one canonical source-bound50002 owner/sequence/exact-clock marker with ordered unique supported expiries.");
}
