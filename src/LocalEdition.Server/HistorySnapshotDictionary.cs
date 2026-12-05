using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

// Only the signed v3 storage envelope uses this dictionary. Signed facts and portable JSON retain their original bytes.
internal sealed class HistorySnapshotDictionary
{
    private static ReadOnlySpan<byte> Magic => "DL-BLOBS-1\n"u8;
    private const int MinimumBytes = 4096;
    private readonly ReadOnlyMemory<byte>[] entries;
    private readonly Dictionary<ReadOnlyMemory<byte>, int> index = new(BytesComparer.Instance);
    internal ReadOnlyMemory<byte> Wire { get; }
    internal JsonConverter<byte[]> Converter { get; }

    private HistorySnapshotDictionary(byte[] owned)
    {
        if (!owned.AsSpan().StartsWith(Magic) || owned.Length < Magic.Length + sizeof(int))
            throw new InvalidDataException("Invalid history snapshot byte dictionary header.");
        var cursor = Magic.Length;
        var count = BinaryPrimitives.ReadInt32LittleEndian(owned.AsSpan(cursor));
        cursor += sizeof(int);
        if ((uint)count > (uint)((owned.Length - cursor) / (sizeof(int) + MinimumBytes)))
            throw new InvalidDataException("Invalid history snapshot byte dictionary entry count.");
        entries = new ReadOnlyMemory<byte>[count];
        for (var i = 0; i < count; i++)
        {
            if (owned.Length - cursor < sizeof(int))
                throw new InvalidDataException("Truncated history snapshot byte dictionary length.");
            var length = BinaryPrimitives.ReadInt32LittleEndian(owned.AsSpan(cursor));
            cursor += sizeof(int);
            if (length < MinimumBytes || length > owned.Length - cursor)
                throw new InvalidDataException("Invalid history snapshot byte dictionary entry length.");
            entries[i] = owned.AsMemory(cursor, length);
            if (!index.TryAdd(entries[i], i))
                throw new InvalidDataException("Duplicate history snapshot byte dictionary entry.");
            cursor += length;
        }
        if (cursor != owned.Length) throw new InvalidDataException("Trailing data in history snapshot byte dictionary.");
        Wire = owned;
        Converter = new ReferenceConverter(this);
    }

    internal static HistorySnapshotDictionary Build(SaveData data)
    {
        var collector = new Collector();
        var options = new JsonSerializerOptions();
        options.Converters.Add(collector);
        JsonSerializer.Serialize(Stream.Null, data, options); // Discover the same serialized fields without writing their base64.
        var cursor = Magic.Length + sizeof(int);
        if (collector.PayloadBytes > Array.MaxLength - cursor)
            throw new InvalidDataException("history snapshot byte dictionary exceeds one segment.");
        var wire = GC.AllocateUninitializedArray<byte>(checked(cursor + (int)collector.PayloadBytes));
        Magic.CopyTo(wire);
        BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(Magic.Length), collector.Values.Count);
        foreach (var value in collector.Values)
        {
            BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(cursor), value.Length);
            cursor += sizeof(int);
            value.AsSpan().CopyTo(wire.AsSpan(cursor));
            cursor += value.Length;
        }
        return new(wire);
    }

    internal static HistorySnapshotDictionary Parse(byte[] wire) => new(wire.AsSpan().ToArray());

    // Only transfer an exclusively owned, integrity-checked file buffer; other callers must use Parse.
    internal static HistorySnapshotDictionary ParseOwned(byte[] wire) => new(wire);

    private sealed class BytesComparer : IEqualityComparer<ReadOnlyMemory<byte>>
    {
        internal static readonly BytesComparer Instance = new();
        public bool Equals(ReadOnlyMemory<byte> a, ReadOnlyMemory<byte> b) => a.Span.SequenceEqual(b.Span);
        public int GetHashCode(ReadOnlyMemory<byte> mem)
        {
            // All indexed blobs are at least MinimumBytes. Samples pick a bucket; equality checks every byte.
            var s = mem.Span;
            return HashCode.Combine(s.Length, BinaryPrimitives.ReadUInt64LittleEndian(s),
                BinaryPrimitives.ReadUInt64LittleEndian(s[(s.Length / 2)..]), BinaryPrimitives.ReadUInt64LittleEndian(s[^8..]));
        }
    }

    private sealed class Collector : JsonConverter<byte[]>
    {
        private readonly HashSet<ReadOnlyMemory<byte>> found = new(BytesComparer.Instance);
        internal readonly List<byte[]> Values = [];
        internal long PayloadBytes;
        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        {
            if (value.Length >= MinimumBytes && found.Add(value))
            {
                Values.Add(value);
                PayloadBytes += sizeof(int) + (long)value.Length;
            }
            writer.WriteNumberValue(0);
        }
        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException("history snapshot dictionary collection only writes.");
    }

    private sealed class ReferenceConverter(HistorySnapshotDictionary owner) : JsonConverter<byte[]>
    {
        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        {
            if (value.Length >= MinimumBytes && owner.index.TryGetValue(value, out var id)) writer.WriteNumberValue(id);
            else writer.WriteBase64StringValue(value);
        }

        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && reader.TryGetBytesFromBase64(out var inline)) return inline;
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var id) && (uint)id < (uint)owner.entries.Length)
                return owner.entries[id].ToArray();
            throw new JsonException("Invalid inline bytes or reference outside the history snapshot byte dictionary.");
        }
    }
}
