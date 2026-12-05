using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

// The table is trained once on the privately owned, fully validated checkpoint before LocalStore.Open returns.
// Only unchanged history can hit; a growable live draft never trains this table.
internal sealed class RecordHashMemo
{
    private static readonly ConditionalWeakTable<SaveData, RecordHashMemo> ByRoot = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly HistorySnapshotDictionary dictionary;
    private readonly JsonSerializerOptions options;
    private readonly FormationReceiptAuthority authority;
    private readonly byte[] signingKey, ticket;
    private sealed record Entry(byte[] Json, int[] ByteEnds, string CanonicalSha);

    private RecordHashMemo(SaveData data, HistorySnapshotDictionary dictionary)
    {
        this.dictionary = dictionary;
        authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Packed history requires its independent authority.");
        signingKey = authority.SigningKey.ToArray();
        ticket = data.TicketSigningKey.ToArray();
        options = new() { Converters = { new WitnessBytes(dictionary.Converter) } };
        var scan = new Scan(options);
        // Every digest below was checked against the full original record during cold validation.
        if (data.FormationReceiptAudit is { } audit)
            foreach (var row in audit.LegacyReceipts.Concat(audit.CurrentReceipts)) Remember(row.OperationKey, row.RecordSha256);
        if (data.SevenDayRebate is { } rebate)
            foreach (var fact in rebate.Spends) Remember(fact.OperationKey, fact.RecordSha256);
        void Remember(string key, string sha)
        {
            if (entries.ContainsKey(key) || !scan.Encode(data.Operations[key])) return;
            if (FormationReceiptPolicy.RecordHash(data.Operations[key]) != sha)
                throw new InvalidDataException("Packed history digest changed after the cold validation.");
            entries.Add(key, new(scan.Written.ToArray(), scan.ByteEnds.ToArray(), sha));
        }
    }

    internal static void BindOpened(SaveData data, HistorySnapshotDictionary dictionary) =>
        ByRoot.Add(data, new(data, dictionary));

    internal static void BindClone(SaveData source, SaveData clone, HistorySnapshotDictionary? dictionary)
    {
        if (ByRoot.TryGetValue(source, out var memo) && ReferenceEquals(dictionary, memo.dictionary))
            ByRoot.Add(clone, memo);
    }

    internal static Func<OperationRecord, string>? Begin(SaveData data)
    {
        if (!ByRoot.TryGetValue(data, out var memo) || !ReferenceEquals(data.FormationReceiptAuthority, memo.authority) ||
            !data.TicketSigningKey.AsSpan().SequenceEqual(memo.ticket) || !memo.authority.SigningKey.AsSpan().SequenceEqual(memo.signingKey)) return null;
        var keys = new Dictionary<OperationRecord, string>(memo.entries.Count, ReferenceEqualityComparer.Instance);
        foreach (var (key, op) in data.Operations)
            if (memo.entries.ContainsKey(key)) keys.TryAdd(op, key);
        var scan = new Scan(memo.options);
        return record => keys.TryGetValue(record, out var k) && scan.Encode(record) && memo.entries[k] is var entry &&
            scan.Written.SequenceEqual(entry.Json) && CollectionsMarshal.AsSpan(scan.ByteEnds).SequenceEqual(entry.ByteEnds)
                ? entry.CanonicalSha : FormationReceiptPolicy.RecordHash(record);
    }

    // Numeric blob IDs are meaningful only at byte-array positions in this exact dictionary. Remember the typed
    // token ends as well, so that even an untyped numeric/string field could never impersonate a blob token.
    [ThreadStatic] private static List<int>? recording;
    private sealed class WitnessBytes(JsonConverter<byte[]> inner) : JsonConverter<byte[]>
    {
        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        {
            inner.Write(writer, value, options);
            recording!.Add(checked((int)(writer.BytesCommitted + writer.BytesPending)));
        }
        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException("The historical record witness is write-only.");
    }

    // Only retain short metadata; never allocate a large array to decide that a record no longer fits.
    private sealed class Scan(JsonSerializerOptions options) : IBufferWriter<byte>
    {
        private readonly byte[] buffer = new byte[4096];
        internal readonly List<int> ByteEnds = [];
        private int count;
        internal ReadOnlySpan<byte> Written => buffer.AsSpan(0, count);
        public void Advance(int bytes) => count = checked(count + bytes);
        public Memory<byte> GetMemory(int sizeHint = 0) => sizeHint <= buffer.Length - count && count < buffer.Length
            ? buffer.AsMemory(count) : throw new TooLarge();
        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        internal bool Encode(OperationRecord record)
        {
            count = 0; ByteEnds.Clear();
            var previous = recording; recording = ByteEnds;
            try
            {
                using var writer = new Utf8JsonWriter(this);
                JsonSerializer.Serialize(writer, record, options);
                writer.Flush();
                return true;
            }
            catch (TooLarge) { return false; }
            finally { recording = previous; }
        }
        private sealed class TooLarge : Exception { }
    }
}
