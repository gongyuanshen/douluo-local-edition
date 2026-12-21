using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalEdition.Server;

internal sealed record CrossReceiptAuthority(
    string Version,
    string PrimaryStoreIdentity,
    string CrossStoreIdentity,
    byte[] SigningKey);

public sealed class CrossWorldStore
{
    public const string RuleVersion = "CS-foundation-local-v1";
    public const string AuthorityVersion = "cross-authority-v1";
    public const string FileName = "cross-save.json";
    public const string AuthoritySuffix = ".cross-authority";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _path;
    private CrossSaveData? _data;
    private ReadOnlyMemory<byte> _publishedBytes;
    private ArrayBufferWriter<byte>? _publishedBuffer;
    private ArrayBufferWriter<byte> _draftBuffer = new();
    private ZoneCatalogEntry[] _zones;
    // The exact committed bytes are also the source of detached drafts, never the caller-owned mutation graph.
    private CrossSaveData CurrentData => _data ??= DecodePublished();
    private object _snapshotVersion = new();
    private readonly CrossReceiptAuthority _authority;
    private CrossGroupDupArchiveStorage _archive = new();
    private CrossGroupDupArchiveSegment[]? _archivePins;

    public string SavePath => _path;
    public object SyncGate => _gate;

    private CrossWorldStore(string path, byte[] bytes, CrossSaveData data, CrossReceiptAuthority authority)
    {
        _path = Path.GetFullPath(path);
        _publishedBytes = bytes;
        _zones = data.Zones.ToArray();
        _data = data;
        _authority = authority;
        _archivePins = data.GroupDupArchive?.ToArray();
    }

    public static string DefaultPathForPrimary(string primarySavePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(primarySavePath))!, FileName);

    public static CrossWorldStore Create(string path, string primaryStoreIdentity, ZoneCatalogEntry[] zones, long activatedAtMs)
    {
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath) || File.Exists(fullPath + AuthoritySuffix))
            throw new IOException($"Cross-server save or authority already exists at {fullPath}.");

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var signingKey = RandomNumberGenerator.GetBytes(32);
        var crossIdentity = Convert.ToHexString(SHA256.HashData(signingKey));
        var authority = new CrossReceiptAuthority(AuthorityVersion, primaryStoreIdentity, crossIdentity, signingKey);
        var data = new CrossSaveData
        {
            SchemaVersion = 1,
            RuleVersion = RuleVersion,
            PrimaryStoreIdentity = primaryStoreIdentity,
            CrossStoreIdentity = crossIdentity,
            ActivatedAtMs = activatedAtMs,
            LastUpdatedAtMs = activatedAtMs,
            Zones = zones.OrderBy(z => z.ZoneId).ToArray(),
            Operations = new Dictionary<string, CrossOperationRecord>(StringComparer.Ordinal),
            Signature = ""
        };
        SealSnapshot(data, authority);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);

        StoreSnapshotWrite.Publish(fullPath + AuthoritySuffix, create: true,
            file => JsonSerializer.Serialize(file, authority, Json));
        try { WriteSnapshot(fullPath, bytes, create: true); }
        catch (Exception error)
        {
            StoreSnapshotWrite.DeleteAfterFailure(fullPath + AuthoritySuffix, error);
            throw;
        }
        return new CrossWorldStore(fullPath, bytes, data, authority);
    }

    public static CrossWorldStore Open(string path, string? expectedPrimaryStoreIdentity = null)
    {
        if (File.Exists(CrossBatchJournal.IntentPath(Path.GetFullPath(path))))
            throw new InvalidDataException("A cross-store batch needs recovery before any save from this set is served.");
        return OpenWithoutRecoveryGuard(path, expectedPrimaryStoreIdentity);
    }

    private static CrossWorldStore OpenWithoutRecoveryGuard(string path, string? expectedPrimaryStoreIdentity)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new InvalidDataException($"Cross-server save file is missing: {fullPath}");
        var authority = LoadAuthority(fullPath);
        var bytes = File.ReadAllBytes(fullPath);
        var data = DecodeVerifiedRoot(bytes, authority);
        if (expectedPrimaryStoreIdentity is not null && data.PrimaryStoreIdentity != expectedPrimaryStoreIdentity)
            throw new InvalidDataException("Cross-server save PrimaryStoreIdentity disagrees with Zone 1 store identity.");
        var archive = CrossGroupDupArchiveStorage.Read(fullPath, data);
        return new CrossWorldStore(fullPath, bytes, data, authority) { _archive = archive };
    }

    internal static bool PendingBatchCanAffectHome(string sharedPath, string homePath, CrossHomeZoneBinding binding)
    {
        var authority = LoadAuthority(sharedPath);
        if (authority.CrossStoreIdentity == binding.CrossStoreIdentity) return true;

        // Only an authenticated, different save set with no matching target may be ignored.
        var shared = DecodeVerifiedRoot(File.ReadAllBytes(sharedPath), authority);
        CrossBatchJournal.RequireAuthenticatedIntent(sharedPath, authority);
        return shared.Zones.Any(zone => string.Equals(CrossBatchJournal.Target(sharedPath, shared.Zones, zone.ZoneId),
            homePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    private static CrossSaveData DecodeVerifiedRoot(byte[] bytes, CrossReceiptAuthority authority)
    {
        var data = JsonSerializer.Deserialize<CrossSaveData>(bytes, Json)
            ?? throw new InvalidDataException("Cross-server save file deserialized to null.");
        ValidateSnapshot(data, authority);
        return data;
    }

    // Called under the primary, cross-store, and all secondary file leases,
    // before the production host serves a request or settles a domain.
    internal static bool RecoverPendingBatch(LocalStore primary)
    {
        var path = DefaultPathForPrimary(primary.SavePath);
        if (!File.Exists(CrossBatchJournal.IntentPath(path))) return false;
        var primaryData = primary.Read();
        var activation = primaryData.FormationReceiptAudit?.CrossFoundation
            ?? throw new InvalidDataException("Pending cross batch has no primary activation.");
        var cross = OpenWithoutRecoveryGuard(path, FormationReceiptPolicy.Identity(primaryData));
        if (activation.CrossStoreIdentity != cross.CurrentData.CrossStoreIdentity || !activation.Zones.SequenceEqual(cross.CurrentData.Zones))
            throw new InvalidDataException("Pending cross-store batch is not from this primary activation.");
        CrossBatchJournal.Recover(path, cross.CurrentData.Zones, cross._authority, cross.CurrentData.GroupDupArchive);
        return true;
    }

    public CrossSaveData Read()
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            return DecodePublished();
        }
    }

    // Internal projections borrow the committed root under its authority and lock; only detached data may leave.
    internal T ReadProjection<T>(Func<CrossSaveData, T> project)
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            return project(CurrentData);
        }
    }

    internal CrossSaveData? ReadWhen(Func<CrossSaveData, bool> shouldRead) =>
        ReadProjection(cross => shouldRead(cross) ? DecodePublished() : null);

    // A caller that needs mutable detached state can copy only its section, not the entire cross save.
    internal T ReadSection<T>(Func<CrossSaveData, T> pick) => ReadProjection(cross => Clone(pick(cross)));

    internal CrossSaveData ReadStartupSnapshot(ref (object? Version, CrossSaveData? Detached) cache)
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            if (ReferenceEquals(cache.Version, _snapshotVersion) && cache.Detached is { } current)
                return current;
            var detached = DecodePublished();
            cache = (_snapshotVersion, detached);
            return detached;
        }
    }

    internal void RequireAuthenticatedAuditSnapshot(CrossSaveData detached)
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            if (detached.CrossStoreIdentity != _authority.CrossStoreIdentity || detached.PrimaryStoreIdentity != _authority.PrimaryStoreIdentity ||
                detached.Signature != CurrentData.Signature ||
                !IsHex64(detached.Signature) || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(detached.Signature),
                    Convert.FromHexString(ComputeDataSignature(detached, _authority.SigningKey))))
                throw new InvalidDataException("The cross audit snapshot does not match its independently authenticated root.");
        }
    }

    // A historical response can already own home gates. The offline-only archive is immutable.
    internal CrossGroupDupArchiveStorage.Entry? ReadArchivedRoom(string id) => Volatile.Read(ref _archive).Room(id);
    internal CrossGroupDupArchiveStorage.Entry? ReadArchivedBattle(string key) => Volatile.Read(ref _archive).Battle(key);

    internal string[] ReadArchiveFiles() => ReadProjection(data =>
        CrossGroupDupArchiveStorage.Files(_path, data).ToArray());

    internal void ValidateGroupDupSource(CrossSaveData data, IReadOnlyDictionary<uint, SaveData> homes)
    {
        if (data.GroupDupArchive is null)
        {
            CrossGroupDupService.ValidateCrossStore(data, homes);
            return;
        }
        RequireAuthenticatedAuditSnapshot(data);
        var archive = CrossGroupDupArchiveStorage.Read(_path, data);
        CrossGroupDupService.ValidateCrossStore(data, homes, archive);
    }

    // This offline caller holds every writer lease; homes and independent authorities do not change.
    internal int ArchiveGroupDup(string expectedSha, IReadOnlyDictionary<uint, SaveData> homes)
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            var working = DecodePublished();
            if (_publishedBytes.Length == 0 || FormationReceiptPolicy.Hash(File.ReadAllBytes(_path)) != expectedSha ||
                FormationReceiptPolicy.Hash(_publishedBytes.ToArray()) != expectedSha)
                throw new InvalidDataException("Cross-groupdup archive requires the exact current shared SHA256.");
            CrossGroupDupService.ValidateCrossStore(working, homes, _archive);
            var moved = CrossGroupDupArchiveStorage.Extract(_path, working);
            if (moved == 0) return 0;

            var archived = CrossGroupDupArchiveStorage.Read(_path, working);
            CrossGroupDupService.ValidateCrossStore(working, homes, archived);
            WritePreparedRoot(working);
            _archivePins = working.GroupDupArchive!.ToArray();
            Volatile.Write(ref _archive, archived);
            return moved;
        }
    }

    public T Commit<T>(Func<CrossSaveData, T> action)
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            var working = DecodePublished();
            var result = action(working);
            FinalizeAndWrite(working);
            return result;
        }
    }

    // The offline caller holds all stable-file writer leases; a format-only batch leaves shared bytes unchanged.
    internal void PublishStorageActivation(IReadOnlyDictionary<uint, Action<string>> homeWriters)
    {
        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            if (!_zones.Select(zone => zone.ZoneId).ToHashSet().SetEquals(homeWriters.Keys))
                throw new InvalidDataException("Cross storage activation requires a writer for every registered home zone.");
            var sharedBytes = File.ReadAllBytes(_path);
            var shared = JsonSerializer.Deserialize<CrossSaveData>(sharedBytes, Json)
                ?? throw new InvalidDataException("Cross storage activation could not read the shared snapshot.");
            ValidateSnapshot(shared, _authority);
            if (shared.Signature != CurrentData.Signature)
                throw new InvalidDataException("The published shared snapshot changed before storage activation.");
            var writers = homeWriters.ToDictionary(pair => pair.Key, pair => new Action<string>(stage =>
            {
                string target = CrossBatchJournal.Target(_path, _zones, pair.Key);
                var authority = FormationReceiptPolicy.LoadAuthority(target)
                    ?? throw new InvalidDataException("Cross storage activation has no independent authority for zone " + pair.Key);
                byte[] beforeHash;
                // A checkpoint pointer is a physical journal input, never the portable home snapshot.
                if (SaveCheckpointStorage.HasPointer(target))
                    beforeHash = SaveCheckpointStorage.HashValidatedPublishedRoot(target, target, authority);
                else
                {
                    using var before = File.OpenRead(target);
                    beforeHash = SHA256.HashData(before);
                }
                pair.Value(stage);
                if (!SaveCheckpointStorage.HasPointer(stage))
                    throw new InvalidDataException("Cross storage activation did not stage a checkpoint root for zone " + pair.Key);
                byte[] afterHash = SaveCheckpointStorage.HashValidatedPublishedRoot(target, stage, authority);
                if (!CryptographicOperations.FixedTimeEquals(beforeHash, afterHash))
                    throw new InvalidDataException("Cross storage activation changed the home snapshot for zone " + pair.Key);
            }));
            writers.Add(0, stage =>
            {
                using var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(sharedBytes);
                file.Flush(flushToDisk: true);
            });
            CrossBatchJournal.Publish(_path, _zones, _authority, writers, _archivePins);
        }
    }

    // Enforces strict deadlock-free lock order: CrossWorldStore -> ZoneId ascending.
    public T CommitWithZones<T>(IEnumerable<(uint ZoneId, LocalStore Store)> zones, Func<CrossSaveData, IReadOnlyDictionary<uint, SaveData>, T> action)
    {
        var ordered = zones.OrderBy(z => z.ZoneId).ToArray();

        lock (_gate)
        {
            ValidateAuthorityOnDisk();
            if (ordered.Select(z => z.ZoneId).Distinct().Count() != ordered.Length ||
                ordered.Any(z => z.ZoneId == 0 || !string.Equals(z.Store.SavePath,
                    CrossBatchJournal.Target(_path, _zones, z.ZoneId), StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Cross batch must receive exactly one owning store per touched zone.");
            return LockNextZone(0, ordered, new Dictionary<uint, SaveData>());
        }

        T LockNextZone(int index, (uint ZoneId, LocalStore Store)[] targets, Dictionary<uint, SaveData> snapshots)
        {
            if (index < targets.Length)
            {
                var current = targets[index];
                lock (current.Store.SyncGate)
                {
                    return LockNextZone(index + 1, targets, snapshots);
                }
            }

            var crossWorking = DecodePublished();
            if (targets.Length == 0)
            {
                var emptyRes = action(crossWorking, snapshots);
                FinalizeAndWrite(crossWorking);
                return emptyRes;
            }

            T result = default!;
            var prepared = new Dictionary<uint, SaveData>();
            ExecuteZoneChain(0, targets, crossWorking, snapshots, prepared, r => result = r);
            RequireUnchangedArchive(crossWorking);
            SealSnapshot(crossWorking, _authority);
            var bytes = SerializeDraft(crossWorking);
            var afterPublication = new Dictionary<uint, Action>();
            try
            {
                var writers = targets.ToDictionary(target => target.ZoneId, target => new Action<string>(path =>
                {
                    var adopt = target.Store.StageCrossSnapshot(path, prepared[target.ZoneId]);
                    if (adopt is not null) afterPublication.Add(target.ZoneId, adopt);
                }));
                writers.Add(0, path =>
                {
                    using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(bytes.Span);
                    file.Flush(flushToDisk: true);
                });
                CrossBatchJournal.Publish(_path, _zones, _authority, writers, _archivePins);
            }
            catch
            {
                if (File.Exists(CrossBatchJournal.IntentPath(_path)))
                    foreach (var target in targets) target.Store.InvalidateCrossBatch();
                throw;
            }
            foreach (var target in targets)
            {
                if (afterPublication.TryGetValue(target.ZoneId, out var adopt)) adopt();
                target.Store.AdoptCrossSnapshot(prepared[target.ZoneId]);
            }
            AdoptPublished(bytes, crossWorking.Zones);
            return result;
        }

        void ExecuteZoneChain(int index, (uint ZoneId, LocalStore Store)[] targets, CrossSaveData crossWorking,
            Dictionary<uint, SaveData> snapshots, Dictionary<uint, SaveData> prepared, Action<T> setResult)
        {
            var target = targets[index];
            target.Store.PrepareCrossMutation(zoneData =>
            {
                snapshots[target.ZoneId] = zoneData;
                if (index + 1 < targets.Length)
                    ExecuteZoneChain(index + 1, targets, crossWorking, snapshots, prepared, setResult);
                else
                    setResult(action(crossWorking, snapshots));
            }, draft => prepared.Add(target.ZoneId, draft));
        }
    }

    public CrossOperationRecord RecordOperation(CrossSaveData working, string key, string feature, string ruleVersion, long committedAtMs, byte[] payload,
        P3cOperationAudit? tourneyAudit = null)
    {
        if (string.IsNullOrWhiteSpace(key) || working.Operations.ContainsKey(key))
            throw new InvalidDataException($"Duplicate or empty cross-server operation key: {key}");
        var payloadSha = FormationReceiptPolicy.Hash(payload);
        var unsigned = new CrossOperationRecord(key, feature, ruleVersion, committedAtMs, payloadSha, payload, "", tourneyAudit);
        var sig = ComputeOperationSignature(unsigned, _authority.SigningKey);
        var signed = unsigned with { Signature = sig };
        working.Operations.Add(key, signed);
        if (committedAtMs > working.LastUpdatedAtMs)
            working.LastUpdatedAtMs = committedAtMs;
        return signed;
    }

    internal string SignPayload(string domain, byte[] payload)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _authority.SigningKey);
        hash.AppendData(Encoding.UTF8.GetBytes(domain + "\0"));
        hash.AppendData(payload);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal bool VerifyPayload(string domain, byte[] payload, string expectedHexSignature)
    {
        if (expectedHexSignature is not { Length: 64 } || !expectedHexSignature.All(char.IsAsciiHexDigit))
            return false;
        var actual = SignPayload(domain, payload);
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(actual),
            Convert.FromHexString(expectedHexSignature));
    }

    private void FinalizeAndWrite(CrossSaveData working)
    {
        RequireUnchangedArchive(working);
        WritePreparedRoot(working);
    }

    private void RequireUnchangedArchive(CrossSaveData working)
    {
        if (working.SchemaVersion != (_archivePins is null ? 1 : CrossGroupDupArchiveStorage.Schema) ||
            !(working.GroupDupArchive ?? []).SequenceEqual(_archivePins ?? []))
            throw new InvalidDataException("Only an explicit offline archive operation can change cross-groupdup storage.");
        foreach (var row in _archive.Entries)
        {
            var key = row.Battle.CrossOperationKey;
            if (working.GroupDup is not { } state || state.Rooms.ContainsKey(row.RoomId) || state.Battles.ContainsKey(key) ||
                !HasExactOperation(key) || !HasExactOperation(row.Acknowledgements.Leader) || !HasExactOperation(row.Acknowledgements.Member))
                throw new InvalidDataException("An ordinary commit changed cold cross-groupdup room or receipt ownership.");
        }

        bool HasExactOperation(string key) => working.Operations.TryGetValue(key, out var operation) &&
            operation.Signature == CurrentData.Operations[key].Signature;
    }

    private void WritePreparedRoot(CrossSaveData working)
    {
        SealSnapshot(working, _authority);
        var bytes = SerializeDraft(working);
        WriteSnapshot(_path, bytes, create: false);
        AdoptPublished(bytes, working.Zones);
    }

    private ReadOnlyMemory<byte> SerializeDraft(CrossSaveData working)
    {
        _draftBuffer.ResetWrittenCount();
        using var writer = new Utf8JsonWriter(_draftBuffer, new JsonWriterOptions { Indented = Json.WriteIndented });
        JsonSerializer.Serialize(writer, working, Json);
        writer.Flush();
        return _draftBuffer.WrittenMemory;
    }

    private void AdoptPublished(ReadOnlyMemory<byte> bytes, ZoneCatalogEntry[] zones)
    {
        // Alternate buffers only after durable publication, so aborts leave the previous byte source untouched.
        var recycle = _publishedBuffer;
        _publishedBuffer = _draftBuffer;
        _draftBuffer = recycle ?? new();
        _publishedBytes = bytes;
        _zones = zones.ToArray();
        _data = null;
        _snapshotVersion = new();
    }

    private void ValidateAuthorityOnDisk()
    {
        if (File.Exists(CrossBatchJournal.IntentPath(_path)))
            throw new InvalidDataException("The shared save transaction was interrupted and must be recovered before reads or writes.");
        var disk = LoadAuthority(_path);
        if (disk.CrossStoreIdentity != _authority.CrossStoreIdentity ||
            disk.PrimaryStoreIdentity != _authority.PrimaryStoreIdentity ||
            !CryptographicOperations.FixedTimeEquals(disk.SigningKey, _authority.SigningKey))
            throw new InvalidDataException("Cross-server authority file on disk changed unexpectedly.");
    }

    private static void SealSnapshot(CrossSaveData data, CrossReceiptAuthority authority) =>
        ValidateSnapshot(data, authority, seal: true);

    internal static void ValidateSnapshot(CrossSaveData data, CrossReceiptAuthority authority) =>
        ValidateSnapshot(data, authority, seal: false);

    private static void ValidateSnapshot(CrossSaveData data, CrossReceiptAuthority authority, bool seal)
    {
        CrossGroupDupArchiveStorage.ValidateHeader(data);
        if (data.RuleVersion != RuleVersion ||
            !IsHex64(data.PrimaryStoreIdentity) || !IsHex64(data.CrossStoreIdentity) ||
            data.ActivatedAtMs <= 0 || data.LastUpdatedAtMs < data.ActivatedAtMs ||
            data.Zones is not { Length: >= 2 } || data.Operations is null || (!seal && !IsHex64(data.Signature)))
            throw new InvalidDataException("Cross-server save header or zone catalog is invalid.");

        if (authority.PrimaryStoreIdentity != data.PrimaryStoreIdentity ||
            authority.CrossStoreIdentity != data.CrossStoreIdentity ||
            Convert.ToHexString(SHA256.HashData(authority.SigningKey)) != authority.CrossStoreIdentity)
            throw new InvalidDataException("Cross-server authority identity does not match CrossSaveData.");

        var zoneIds = new HashSet<uint>();
        foreach (var z in data.Zones)
        {
            if (z is null || z.ZoneId == 0 || !zoneIds.Add(z.ZoneId) || string.IsNullOrWhiteSpace(z.Name) ||
                z.RegionId == 0 || string.IsNullOrWhiteSpace(z.RegionName) || string.IsNullOrWhiteSpace(z.RegionPrefix) ||
                z.OpensAtMs == 0 || string.IsNullOrWhiteSpace(z.RelativeSavePath))
                throw new InvalidDataException("Cross-server zone catalog contains an invalid or duplicate zone entry.");
        }
        if (!zoneIds.Contains(1u))
            throw new InvalidDataException("Cross-server zone catalog must include Zone 1.");

        var expectedDataSig = ComputeDataSignature(data, authority.SigningKey);
        if (seal)
            data.Signature = expectedDataSig;
        else if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expectedDataSig), Convert.FromHexString(data.Signature)))
            throw new InvalidDataException("Cross-server save HMAC signature verification failed.");

        foreach (var (key, op) in data.Operations)
        {
            if (op is null || op.Key != key || string.IsNullOrWhiteSpace(op.Feature) || string.IsNullOrWhiteSpace(op.RuleVersion) ||
                op.CommittedAtMs <= 0 || op.Payload is null || FormationReceiptPolicy.Hash(op.Payload) != op.PayloadSha256 ||
                !IsHex64(op.Signature))
                throw new InvalidDataException($"Cross-server operation {key} has invalid header or payload digest.");
            var expectedOpSig = ComputeOperationSignature(op, authority.SigningKey);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expectedOpSig), Convert.FromHexString(op.Signature)))
                throw new InvalidDataException($"Cross-server operation {key} failed HMAC verification.");
        }

        if (data.DragonTreasureFrozenWindows is not null)
        {
            if (data.DragonTreasureRank is null)
                throw new InvalidDataException("Cross-server save contains frozen dragon-treasure windows before DT-rank-local-v1 activation.");
            foreach (var (windowId, frozen) in data.DragonTreasureFrozenWindows)
            {
                if (frozen is null || frozen.WindowId != windowId || frozen.RuleVersion != DragonTreasureWireSchema.RankVersion ||
                    frozen.SourceSha256 != DragonTreasureWireSchema.SourceSha256 || frozen.HighRows is null || frozen.NormalRowsByZone is null ||
                    !IsHex64(frozen.SnapshotSha256) || !IsHex64(frozen.Signature))
                    throw new InvalidDataException($"Cross-server frozen dragon-treasure window {windowId} is structurally invalid.");
                var unsigned = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    frozen.RuleVersion,
                    frozen.SourceSha256,
                    frozen.WindowId,
                    frozen.StartsAtMs,
                    frozen.EndsAtMs,
                    frozen.ClosesAtMs,
                    frozen.FrozenAtMs,
                    frozen.HighRows,
                    frozen.NormalRowsByZone
                });
                if (FormationReceiptPolicy.Hash(unsigned) != frozen.SnapshotSha256)
                    throw new InvalidDataException($"Cross-server frozen dragon-treasure window {windowId} digest mismatch.");
                var prefix = Encoding.UTF8.GetBytes("dt-frozen-window-v1\0");
                var buf = new byte[prefix.Length + unsigned.Length];
                prefix.CopyTo(buf, 0);
                unsigned.CopyTo(buf, prefix.Length);
                var expectedFrozenSig = Convert.ToHexString(HMACSHA256.HashData(authority.SigningKey, buf));
                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expectedFrozenSig), Convert.FromHexString(frozen.Signature)))
                    throw new InvalidDataException($"Cross-server frozen dragon-treasure window {windowId} failed HMAC verification.");
            }
        }

        WeekTargetService.ValidateCrossState(data);
    }

    private static CrossReceiptAuthority LoadAuthority(string savePath)
    {
        var authPath = Path.GetFullPath(savePath) + AuthoritySuffix;
        if (!File.Exists(authPath))
            throw new InvalidDataException($"Cross-server authority anchor is missing: {authPath}");
        var authority = JsonSerializer.Deserialize<CrossReceiptAuthority>(File.ReadAllBytes(authPath))
            ?? throw new InvalidDataException("Cross-server authority file is null.");
        if (authority.Version != AuthorityVersion || !IsHex64(authority.PrimaryStoreIdentity) ||
            !IsHex64(authority.CrossStoreIdentity) || authority.SigningKey is not { Length: 32 })
            throw new InvalidDataException("Cross-server authority file has invalid version, identity, or key length.");
        return authority;
    }

    private CrossSaveData DecodePublished() =>
        JsonSerializer.Deserialize<CrossSaveData>(_publishedBytes.Span, Json)
        ?? throw new InvalidDataException("Committed cross snapshot deserialized to null.");

    private static void WriteSnapshot(string path, ReadOnlyMemory<byte> bytes, bool create) =>
        StoreSnapshotWrite.Publish(path, create, file => file.Write(bytes.Span));

    private static T Clone<T>(T data) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(data, Json), Json)!;

    private static string ComputeDataSignature(CrossSaveData data, byte[] signingKey) =>
        ComputeJsonSignature(data.UnsignedView(), signingKey, "cross-save-v1\0"u8);

    private static string ComputeOperationSignature(CrossOperationRecord record, byte[] signingKey) =>
        ComputeJsonSignature(record with { Signature = "" }, signingKey, "cross-op-v1\0"u8);

    private static string ComputeJsonSignature<T>(T value, byte[] signingKey, ReadOnlySpan<byte> domain)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, signingKey);
        hash.AppendData(domain);
        return Convert.ToHexString(CanonicalJsonHash.Finish(hash, value, Json));
    }

    private static bool IsHex64(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
