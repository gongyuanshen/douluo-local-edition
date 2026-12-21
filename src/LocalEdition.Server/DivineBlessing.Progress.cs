using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

internal static partial class DivineBlessing
{
    // Keep paid levels with their formation, including frozen world inputs; never persist effective levels.
    private const int Field = 50003; // 50001 = hidden weapon, 50002 = timed night-market buffs
    private sealed record Progress(ulong Owner, string Source, uint[] Levels,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong[]? BreakSealMasks = null);

    private static (uint[] Levels, ulong[] BreakSealMasks)? ReadState(EnterWorldResponse world, MemoryStream? clean = null)
    {
        var raw = world.Formation.Baseline.ToByteArray();
        using var input = new CodedInputStream(raw);
        (uint[] Levels, ulong[] BreakSealMasks)? state = null;
        while (!input.IsAtEnd)
        {
            var start = (int)input.Position;
            var tag = input.ReadTag();
            if (WireFormat.GetTagFieldNumber(tag) != Field)
            {
                input.SkipLastField();
                clean?.Write(raw, start, (int)input.Position - start);
                continue;
            }
            if (state != null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                throw new InvalidDataException("Duplicate or malformed divine blessing progress.");
            var bytes = input.ReadBytes().ToByteArray();
            var saved = JsonSerializer.Deserialize<Progress>(bytes);
            if (saved == null || saved.Owner != world.Profile.Baseline.Role.PlayerId ||
                (saved.Source != Source && saved.Source != LegacySource) ||
                saved.Levels == null || saved.Levels.Length != Rules.Groups.Length || !saved.Levels.Any(n => n > 0) ||
                !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(saved)))
                throw new InvalidDataException("Divine blessing owner, table or paid levels differ.");
            var isLegacy = saved.Source == LegacySource;
            if (isLegacy)
            {
                if (saved.BreakSealMasks is not null || saved.Levels.Where((n, i) => n > LegacyLimits[i]).Any())
                    throw new InvalidDataException("Legacy divine blessing progress exceeds 116-tier bounds or carries break-seal metadata.");
            }
            else
            {
                if (saved.Levels.Where((n, i) => n > Rules.Groups[i].Levels.Length).Any())
                    throw new InvalidDataException("Divine blessing paid levels exceed 40-level table bounds.");
                if (saved.BreakSealMasks is { } masks)
                {
                    if (masks.Length != Rules.Groups.Length || !masks.Any(m => m != 0) ||
                        masks.Where((m, i) => (m >> checked((int)saved.Levels[i])) != 0).Any())
                        throw new InvalidDataException("Divine blessing break-seal mask exceeds paid levels or is malformed.");
                }
            }
            state = (saved.Levels, saved.BreakSealMasks ?? new ulong[Rules.Groups.Length]);
        }
        return state;
    }

    internal static bool IsLegacySavedWorld(byte[] worldBytes)
    {
        var world = EnterWorldResponse.Parser.ParseFrom(worldBytes);
        var raw = world.Formation.Baseline.ToByteArray();
        using var input = new CodedInputStream(raw);
        while (!input.IsAtEnd)
        {
            var tag = input.ReadTag();
            if (WireFormat.GetTagFieldNumber(tag) != Field)
            {
                input.SkipLastField();
                continue;
            }
            if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited) return false;
            var saved = JsonSerializer.Deserialize<Progress>(input.ReadBytes().ToByteArray());
            return saved?.Source == LegacySource;
        }
        return false;
    }

    private static void Write(EnterWorldResponse world, MemoryStream clean, uint[] paid, ulong[] breakSealMasks, string sourceId)
    {
        if (paid.Any(n => n > 0))
        {
            ulong[]? persistedMasks = breakSealMasks.Any(m => m != 0) ? breakSealMasks : null;
            var saved = new Progress(world.Profile.Baseline.Role.PlayerId, sourceId, paid, persistedMasks);
            using var output = new CodedOutputStream(clean, true);
            output.WriteTag(Field, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(saved)));
            output.Flush();
        }
        world.Formation.Baseline = FormationBaseline.Parser.ParseFrom(clean.ToArray());
    }

    internal static void Project(GrowthState state, AccountRecord account, EnterWorldResponse world, bool allowZero = false)
    {
        var saved = ReadState(world);
        if (saved is null && !allowZero)
            throw new InvalidDataException("Paid divine blessing upgrade has no formation progress.");
        var paid = saved?.Levels ?? new uint[Rules.Groups.Length];
        var masks = saved?.BreakSealMasks ?? new ulong[Rules.Groups.Length];
        var main = Roster(world, GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState));
        for (var i = 0; i < Rules.Groups.Length; i++)
        {
            var group = Rules.Groups[i];
            var effective = Effective(group, paid[i], masks[i], main, world.Profile.Baseline.Role.Level);
            state.Godspeed.Add(new Godspeed { GroupId = group.Id, Level = paid[i], EffectiveLevel = effective, Active = effective > 0 });
        }
    }

    internal static void ValidateRows(GrowthState state)
    {
        if (state.Godspeed.Count != Rules.Groups.Length)
            throw new InvalidDataException("A divine blessing receipt must include all six groups.");
        for (int i = 0; i < Rules.Groups.Length; i++)
        {
            var row = state.Godspeed[i];
            if (row.GroupId != Rules.Groups[i].Id || row.Level > Rules.Groups[i].Levels.Length || row.EffectiveLevel > row.Level ||
                !row.Equals(new Godspeed { GroupId = row.GroupId, Level = row.Level,
                    EffectiveLevel = row.EffectiveLevel, Active = row.EffectiveLevel > 0 }))
                throw new InvalidDataException("Invalid paid or active divine blessing level.");
        }
    }

    internal static void Match(EnterWorldResponse world, uint[]? expected, ulong[]? expectedBreakSeals = null)
    {
        var normalizedExpected = expected is null || !expected.Any(n => n > 0) ? null : expected;
        var live = ReadState(world);
        if (live == null ? normalizedExpected != null : normalizedExpected == null || !live.Value.Levels.SequenceEqual(normalizedExpected))
            throw new InvalidDataException("Live divine blessing progress differs from protected CMD224 operations.");
        if (expectedBreakSeals is not null)
        {
            var liveMasks = live?.BreakSealMasks ?? new ulong[Rules.Groups.Length];
            if (!liveMasks.SequenceEqual(expectedBreakSeals))
                throw new InvalidDataException("Live divine blessing break-seal masks differ from protected CMD224 operations.");
        }
    }

    internal static void Audit(ExecuteGrowthActionRequest request, byte[] response, ref uint[]? paid, ref ulong[]? breakSealMasks)
    {
        if (request.Action == GrowthAction.GodspeedUpgrade)
        {
            var i = Index(request.GroupId);
            paid ??= new uint[Rules.Groups.Length];
            breakSealMasks ??= new ulong[Rules.Groups.Length];
            if (i < 0 || paid[i] >= Rules.Groups[i].Levels.Length || Rules.Groups[i].Levels[paid[i]].Id != request.DefinitionId ||
                request.Quantity is not (0 or BreakSealItemId))
                throw new InvalidDataException("A divine blessing receipt skipped or repeated a paid level.");
            var state = ExecuteGrowthActionResponse.Parser.ParseFrom(response).State;
            ValidateRows(state);
            paid[i]++;
            if (request.Quantity == BreakSealItemId)
                breakSealMasks[i] = SetSealBroken(breakSealMasks[i], paid[i]);
            if (!state.Godspeed.Select(row => row.Level).SequenceEqual(paid))
                throw new InvalidDataException("Divine blessing receipt progress differs from its signed predecessors.");
            return;
        }
        if (IsRebirthRequest(request))
        {
            var i = Index(request.GroupId);
            if (i < 0 || request.DefinitionId != 0 || request.Quantity != 0 || paid is null || paid[i] == 0)
                throw new InvalidDataException("A divine blessing rebirth receipt targets an invalid or zero-level group.");
            breakSealMasks ??= new ulong[Rules.Groups.Length];
            var state = ExecuteGrowthActionResponse.Parser.ParseFrom(response).State;
            ValidateRows(state);
            paid[i] = 0;
            breakSealMasks[i] = 0;
            if (!state.Godspeed.Select(row => row.Level).SequenceEqual(paid))
                throw new InvalidDataException("Divine blessing rebirth receipt progress differs from its signed predecessors.");
            if (!paid.Any(n => n > 0))
            {
                paid = null;
                breakSealMasks = null;
            }
        }
    }
}
