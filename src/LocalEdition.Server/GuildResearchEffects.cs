using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record GuildResearchEffectContext(string Version, string SourceSha256, ulong AccountId,
    ulong GuildId, ulong MembershipGeneration, IReadOnlyDictionary<uint, uint> LearnedLevels);
public sealed record GuildResearchIncomeAudit(GuildResearchEffectContext Context, uint StageType, uint StartingLevel,
    uint StaminaCost, bool Victory, ulong Experience);

public static class GuildResearchEffects
{
    public const int Field = 19016;
    public const string Version = "guild-research-effects-v1";
    private const ushort BattleCommand = (ushort)DLHH.Protocol.Boot.V1.CommandId.StartDungeonBattle;
    private const ushort SweepCommand = (ushort)DLHH.Protocol.Boot.V1.CommandId.AdvanceDungeonSweep;

    public static GuildResearchEffectContext? Capture(SaveData data, ulong accountId)
    {
        if (data.GuildResearch is null) return null;
        var membership = GuildService.CurrentMembership(data, accountId);
        // The research domain stores a personal row only after the first paid learning operation.
        var levels = data.GuildResearch.Accounts.TryGetValue(accountId, out var account) ? account.LearnedLevels : [];
        return new(Version, GuildResearchCatalog.SourceSha256, accountId, membership.GuildId, membership.Generation,
            levels.OrderBy(row => row.Key).ToDictionary(row => row.Key, row => row.Value));
    }

    public static EnterWorldResponse Bind(EnterWorldResponse world, GuildResearchEffectContext? context)
    {
        var clean = StripContext(world);
        if (context is null) return EnterWorldResponse.Parser.ParseFrom(clean);
        Validate(context);
        if (context.AccountId != world.Profile.Baseline.Role.PlayerId) throw new InvalidDataException("Guild research effects belong to another world owner.");
        using var stream = new MemoryStream(); stream.Write(clean);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(Field, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(Payload(context))); output.Flush(); }
        return EnterWorldResponse.Parser.ParseFrom(stream.ToArray());
    }

    internal static EnterWorldResponse RefreshSavedWorld(AccountRecord account, EnterWorldResponse world, GuildResearchEffectContext? context)
    {
        using var input = new CodedInputStream(account.World!);
        ByteString? saved = null;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) != Field) { input.SkipLastField(); continue; }
            if (tag != WireFormat.MakeTag(Field, WireFormat.WireType.LengthDelimited) || saved is not null) throw Invalid();
            saved = input.ReadBytes();
        }
        if (context is null) return saved is null ? world : Bind(world, null);
        Validate(context);
        if (context.AccountId != world.Profile.Baseline.Role.PlayerId) throw Invalid();
        return saved is not null && saved.Span.SequenceEqual(Payload(context)) ? world : Bind(world, context);
    }

    public static DLHH.Protocol.Guild.V1.GuildEntrySnapshot BindEntry(DLHH.Protocol.Guild.V1.GuildEntrySnapshot entry, GuildResearchEffectContext? context)
    {
        var clean = StripContext(entry);
        if (context is null) return DLHH.Protocol.Guild.V1.GuildEntrySnapshot.Parser.ParseFrom(clean);
        Validate(context);
        using var stream = new MemoryStream(); stream.Write(clean);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(Field, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(Payload(context))); output.Flush(); }
        return DLHH.Protocol.Guild.V1.GuildEntrySnapshot.Parser.ParseFrom(stream.ToArray());
    }

    public static GuildResearchEffectContext? Read(EnterWorldResponse world) => ReadContext(world,world.Profile.Baseline.Role.PlayerId);
    public static GuildResearchEffectContext? Read(DLHH.Protocol.Guild.V1.GuildEntrySnapshot entry, ulong owner) => ReadContext(entry,owner);

    private static GuildResearchEffectContext? ReadContext(IMessage message, ulong expectedOwner)
    {
        var payload = ScanContext(message, clean: null);
        if (payload is null) return null;
        using var input = new CodedInputStream(payload);
        if (input.ReadTag() != 10) throw Invalid(); var version = input.ReadString();
        if (input.ReadTag() != 18) throw Invalid(); var source = input.ReadString();
        if (input.ReadTag() != 24) throw Invalid(); var owner = input.ReadUInt64();
        if (input.ReadTag() != 32) throw Invalid(); var guild = input.ReadUInt64();
        if (input.ReadTag() != 40) throw Invalid(); var generation = input.ReadUInt64();
        var levels = new Dictionary<uint, uint>(); uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag != 50) throw Invalid(); using var row = new CodedInputStream(input.ReadBytes().ToByteArray());
            if (row.ReadTag() != 8) throw Invalid(); var id = row.ReadUInt32();
            if (row.ReadTag() != 16) throw Invalid(); var level = row.ReadUInt32();
            if (row.ReadTag() != 0 || !levels.TryAdd(id, level)) throw Invalid();
        }
        var context = new GuildResearchEffectContext(version, source, owner, guild, generation, levels); Validate(context);
        if (owner != expectedOwner || !payload.AsSpan().SequenceEqual(Payload(context))) throw Invalid();
        return context;
    }

    public static void Validate(EnterWorldResponse world) => _ = Read(world);
    public static void Validate(GuildResearchEffectContext context)
    {
        if (context.Version != Version || context.SourceSha256 != GuildResearchCatalog.SourceSha256 || context.AccountId == 0 ||
            context.MembershipGeneration == 0 || context.LearnedLevels is null || context.LearnedLevels.Any(row =>
                row.Key is < 1 or > 9 || row.Value == 0 || !GuildResearchCatalog.Shared.Has(row.Key, row.Value))) throw Invalid();
    }

    public static void ValidateCurrent(SaveData data, ulong accountId)
    {
        var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
        var expected = Capture(data, accountId); var actual = Read(world);
        if (expected is null ? actual is not null : actual is null || !Payload(expected).AsSpan().SequenceEqual(Payload(actual)))
            throw new InvalidDataException("Current world guild research context differs from its actual membership and paid learned source levels.");
    }

    public static IReadOnlyDictionary<string, decimal> Attributes(GuildResearchEffectContext? context, DLHH.Protocol.Formation.V1.HeroSummary hero)
    {
        if (context is null || context.GuildId == 0 || PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId)) return new Dictionary<string, decimal>();
        return context.LearnedLevels.Where(row => row.Key <= 8).SelectMany(row => GuildResearchCatalog.Shared.Row(row.Key, row.Value).Attributes)
            .GroupBy(row => row.Key).ToDictionary(group => group.Key, group => group.Sum(row => row.Value));
    }

    public static decimal Experience(GuildResearchEffectContext? context, ulong source, uint stageType)
    {
        if (context is null) return source;
        Validate(context);
        return context.GuildId != 0 && stageType is 1 or 2 && context.LearnedLevels.TryGetValue(9, out var level)
            ? source * (1 + GuildResearchCatalog.Shared.Row(9, level).Attributes["exppercent"]) : source;
    }

    public static void ValidateEconomicOperation(string key, OperationRecord operation, ushort command)
    {
        if (operation.GuildResearchIncome is not { } audit)
        {
            if (operation.GuildResearchContext is not null && command is BattleCommand or SweepCommand)
                throw new InvalidDataException("Frozen guild research dungeon context is missing its exact income audit.");
            return;
        }
        Validate(audit.Context);
        if (audit.StageType is not (1 or 2 or 4) || audit.StartingLevel is < 1 or > 180 || audit.StaminaCost == 0 ||
            !key.StartsWith(audit.Context.AccountId + "/", StringComparison.Ordinal) || command is not (BattleCommand or SweepCommand) ||
            operation.GuildResearchContext is not { } context || !Payload(context).AsSpan().SequenceEqual(Payload(audit.Context)))
            throw new InvalidDataException("Frozen guild research dungeon income owner, source or actual context differs.");
        var source = checked((ulong)audit.StartingLevel * 10 * (audit.StaminaCost / 5));
        var expected = audit.Victory ? checked((ulong)decimal.Floor(Experience(audit.Context, source, audit.StageType))) : 0;
        if (operation.TitleEconomy is { } title)
        {
            TitleEffects.ValidateEconomy(title);
            if (title.GuildResearchContext is not { } research || !Payload(research).AsSpan().SequenceEqual(Payload(audit.Context)) ||
                title.StartingLevel != audit.StartingLevel || title.StageType != audit.StageType || title.StaminaCost != audit.StaminaCost || title.Victory != audit.Victory)
                throw new InvalidDataException("Frozen guild-before-title dungeon income order or starting state differs.");
            expected = title.Experience;
        }
        using var json = System.Text.Json.JsonDocument.Parse(operation.Response);
        var raw = json.RootElement.GetProperty("Response").GetBytesFromBase64();
        DLHH.Protocol.Dungeon.V1.DungeonBattleCommit commit;
        if (command == BattleCommand)
        {
            var result = DLHH.Protocol.Battle.V1.BattleResult.Parser.ParseFrom(raw);
            if ((result.Settlement.Completion == DLHH.Protocol.Battle.V1.BattleCompletionReason.Victory) != audit.Victory)
                throw new InvalidDataException("Frozen research income victory differs from the actual battle.");
            commit = DLHH.Protocol.Dungeon.V1.DungeonBattleCommit.Parser.ParseFrom(result.StateOps);
        }
        else
        {
            var result = DLHH.Protocol.Dungeon.V1.AdvanceDungeonSweepResponse.Parser.ParseFrom(raw); commit = result.Commit;
            if (!audit.Victory || result.Runs.Count != 1 || result.Runs[0].BaseExperience != expected || result.CumulativeBaseExperience != expected)
                throw new InvalidDataException("Frozen research income differs from the actual single sweep.");
        }
        if (audit.Experience != expected || commit.StageType != audit.StageType || commit.BaseExperience != expected)
            throw new InvalidDataException("Dungeon income differs from its frozen source guild research and title sequence.");
    }

    private static byte[] StripContext(IMessage message)
    {
        using var clean = new MemoryStream();
        _ = ScanContext(message, clean);
        return clean.ToArray();
    }

    private static byte[]? ScanContext(IMessage message, MemoryStream? clean)
    {
        var bytes = message.ToByteArray(); using var input = new CodedInputStream(bytes); byte[]? payload = null;
        while (!input.IsAtEnd)
        {
            var start = input.Position; var tag = input.ReadTag();
            if (WireFormat.GetTagFieldNumber(tag) == Field)
            {
                if (tag != WireFormat.MakeTag(Field, WireFormat.WireType.LengthDelimited) || payload is not null) throw Invalid();
                payload = input.ReadBytes().ToByteArray();
            }
            else { input.SkipLastField(); clean?.Write(bytes, checked((int)start), checked((int)(input.Position - start))); }
        }
        return payload;
    }

    private static byte[] Payload(GuildResearchEffectContext context)
    {
        using var stream = new MemoryStream(); using var output = new CodedOutputStream(stream, true);
        output.WriteTag(1, WireFormat.WireType.LengthDelimited); output.WriteString(context.Version);
        output.WriteTag(2, WireFormat.WireType.LengthDelimited); output.WriteString(context.SourceSha256);
        output.WriteTag(3, WireFormat.WireType.Varint); output.WriteUInt64(context.AccountId);
        output.WriteTag(4, WireFormat.WireType.Varint); output.WriteUInt64(context.GuildId);
        output.WriteTag(5, WireFormat.WireType.Varint); output.WriteUInt64(context.MembershipGeneration);
        foreach (var level in context.LearnedLevels.OrderBy(row => row.Key))
        {
            using var row = new MemoryStream(); using (var writer = new CodedOutputStream(row, true))
            { writer.WriteTag(1, WireFormat.WireType.Varint); writer.WriteUInt32(level.Key); writer.WriteTag(2, WireFormat.WireType.Varint); writer.WriteUInt32(level.Value); writer.Flush(); }
            output.WriteTag(6, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(row.ToArray()));
        }
        output.Flush(); return stream.ToArray();
    }

    private static InvalidDataException Invalid() => new("Guild research requires exactly one canonical source-bound19016 context with real owner, membership generation and supported paid learned levels.");
}
