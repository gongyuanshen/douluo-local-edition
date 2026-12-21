using System.Runtime.CompilerServices;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed partial class LocalStore
{
    private static readonly ConditionalWeakTable<HistorySnapshotDictionary, JsonSerializerOptions> HistorySnapshotOptions = new();
    internal static JsonSerializerOptions HistoryOptions(HistorySnapshotDictionary dictionary) =>
        HistorySnapshotOptions.GetValue(dictionary, static d =>
        {
            var options = new JsonSerializerOptions(SaveWriteJson);
            options.Converters.Insert(0, d.Converter);
            return options;
        });

    private static readonly JsonSerializerOptions MinifiedSaveJson = new(SaveWriteJson) { WriteIndented = false };

    internal static void ExpandHistorySnapshotToStream(ReadOnlyMemory<byte> compact, HistorySnapshotDictionary dictionary, bool minified, Stream destination)
    {
        var data = JsonSerializer.Deserialize<SaveData>(compact.Span, HistoryOptions(dictionary))
            ?? throw new InvalidDataException("History checkpoint does not contain a save.");
        JsonSerializer.Serialize(destination, data, minified ? MinifiedSaveJson : SaveWriteJson);
    }

    internal static byte[] ExpandHistorySnapshot(ReadOnlyMemory<byte> compact, HistorySnapshotDictionary dictionary, bool minified)
    {
        var data = JsonSerializer.Deserialize<SaveData>(compact.Span, HistoryOptions(dictionary))
            ?? throw new InvalidDataException("History checkpoint does not contain a save.");
        return JsonSerializer.SerializeToUtf8Bytes(data, minified ? MinifiedSaveJson : SaveWriteJson);
    }

    private static ReadOnlyMemory<byte> RenderCheckpointSnapshot(SaveData data, SaveCheckpointStorage checkpoints) =>
        RenderSnapshot(data, checkpoints.Snapshot.Length, checkpoints.HistoryDictionary is { } d ? HistoryOptions(d) : null);

    internal bool UsesHistoryStorage => _checkpoints?.HistoryDictionary is not null;

    internal byte[] StageHistoryStorage(string portableSha, bool pack)
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            RequireNoPendingCrossBatch(_path, _data);
            var authority = _data.FormationReceiptAuthority
                ?? throw new InvalidDataException("History storage requires an existing independent formation authority.");
            if (pack)
            {
                var (sha, _, minified) = InspectPersistedSnapshotLocked();
                if (sha != portableSha)
                    throw new InvalidDataException("History storage requires the exact verified portable backup.");
                var dictionary = HistorySnapshotDictionary.Build(_data);
                ReadOnlyMemory<byte> encoded = RenderSnapshot(_data, 1024 * 1024, HistoryOptions(dictionary));
                return SaveCheckpointStorage.StageHistoryRoot(_path, _checkpoints, authority, dictionary, encoded, portableSha, minified, _data.FormationReceiptAudit?.CrossFoundation?.Zones);
            }
            var before = ExportPersistedSnapshot();
            if (FormationReceiptPolicy.Hash(before) != portableSha)
                throw new InvalidDataException("History storage requires the exact verified portable backup.");
            // Explicit restore also writes compact standard JSON. Preserve its physical portable bytes.
            bool unpackedMinified = before.Length > 1 && before[1] == (byte)'"';
            return SaveCheckpointStorage.StageHistoryRoot(_path, _checkpoints, authority, null, before, portableSha, unpackedMinified, _data.FormationReceiptAudit?.CrossFoundation?.Zones);
        }
    }
}
