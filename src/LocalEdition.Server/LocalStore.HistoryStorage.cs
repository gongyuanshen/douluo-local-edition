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
            var before = ExportPersistedSnapshot();
            if (FormationReceiptPolicy.Hash(before) != portableSha)
                throw new InvalidDataException("History storage requires the exact verified portable backup.");
            var dictionary = pack ? HistorySnapshotDictionary.Build(_data) : null;
            ReadOnlyMemory<byte> encoded = dictionary is null ? before :
                RenderSnapshot(_data, 1024 * 1024, HistoryOptions(dictionary));
            // Explicit restore also writes compact standard JSON. Preserve its physical portable bytes.
            bool minified = before.Length > 1 && before[1] == (byte)'"';
            return SaveCheckpointStorage.StageHistoryRoot(_path, _checkpoints, authority, dictionary, encoded, portableSha, minified, _data.FormationReceiptAudit?.CrossFoundation?.Zones);
        }
    }
}
