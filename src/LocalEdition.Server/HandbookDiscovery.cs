using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

// Handbook lighting survives losing a card. Observed once per commit so every acquisition and removal path is covered
// (recruit, rewards, mirror, upgrade materials, recovery); the field stays absent until a definition would actually be lost.
public static class HandbookDiscovery
{
    public static void Observe(SaveData before, SaveData after)
    {
        var old = before.Accounts.ToDictionary(x => x.AccountId);
        foreach (var account in after.Accounts)
        {
            if (account.World is null) continue;
            old.TryGetValue(account.AccountId, out var prior);
            if (prior?.World is { } priorWorld && priorWorld.AsSpan().SequenceEqual(account.World)) continue;
            var now = Definitions(account.World);
            var was = prior?.World is { } w ? Definitions(w) : [];
            var known = account.DiscoveredHandbookDefinitions;
            if (known is null && was.IsSubsetOf(now)) continue;
            var merged = new SortedSet<uint>(known ?? []); merged.UnionWith(was); merged.UnionWith(now);
            if (known is null || merged.Count != known.Count) account.DiscoveredHandbookDefinitions = [.. merged];
        }
    }

    public static HashSet<uint> Discovered(AccountRecord account, EnterWorldResponse world)
    {
        var all = world.Heroes.SelectMany(b => b.BaselineChunk.Heroes).Select(h => h.HeroDefinitionId).ToHashSet();
        all.UnionWith(account.DiscoveredHandbookDefinitions ?? []);
        return all;
    }

    // Wire scan of heroes -> baseline_chunk -> heroes -> hero_definition_id. Every commit is observed, so a full
    // EnterWorldResponse parse of a 99999-partner save per commit is far too slow; this only walks the four fields.
    private static readonly int[] DefinitionPath = BuildPath();

    private static int[] BuildPath()
    {
        var heroes = EnterWorldResponse.Descriptor.FindFieldByNumber(EnterWorldResponse.HeroesFieldNumber);
        var chunk = heroes.MessageType.Fields.InDeclarationOrder().Single(x => x.PropertyName == "BaselineChunk");
        var summaries = chunk.MessageType.Fields.InDeclarationOrder().Single(x => x.PropertyName == "Heroes");
        var definition = summaries.MessageType.Fields.InDeclarationOrder().Single(x => x.PropertyName == "HeroDefinitionId");
        return [heroes.FieldNumber, chunk.FieldNumber, summaries.FieldNumber, definition.FieldNumber];
    }

    private static HashSet<uint> Definitions(byte[] world)
    {
        var result = new HashSet<uint>(); Scan(world, 0, result); return result;
    }

    private static void Scan(ReadOnlySpan<byte> data, int depth, HashSet<uint> into)
    {
        var target = DefinitionPath[depth]; var i = 0;
        while (i < data.Length)
        {
            var tag = Varint(data, ref i); var field = (int)(tag >> 3);
            switch ((int)(tag & 7))
            {
                case 0: var value = Varint(data, ref i); if (depth == 3 && field == target) into.Add(checked((uint)value)); break;
                case 1: i = checked(i + 8); break;
                case 5: i = checked(i + 4); break;
                case 2:
                    var length = checked((int)Varint(data, ref i));
                    if (length < 0 || i + length > data.Length) throw new InvalidDataException("Saved world is truncated.");
                    if (depth < 3 && field == target) Scan(data.Slice(i, length), depth + 1, into);
                    i += length; break;
                default: throw new InvalidDataException("Saved world uses an unsupported wire type.");
            }
        }
        if (i != data.Length) throw new InvalidDataException("Saved world is truncated.");
    }

    private static ulong Varint(ReadOnlySpan<byte> data, ref int i)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (i >= data.Length) throw new InvalidDataException("Saved world is truncated.");
            var b = data[i++]; value |= (ulong)(b & 0x7F) << shift; if (b < 0x80) return value;
        }
        throw new InvalidDataException("Saved world has an invalid varint.");
    }
}