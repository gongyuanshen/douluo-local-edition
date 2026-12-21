using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

// The only commit record is the signed root. Segments are immutable inputs, never recovered by discovery.
internal sealed class SaveCheckpointStorage
{
    private static ReadOnlySpan<byte> Magic => "DOULUO-CHECKPOINT-V1\n"u8;
    private const int MaxDeltas = 32;
    private const int PrewriteFromDeltas = 24;
    private const int MaxPatches = 8192;
    private const int DeltaHeader = 76;
    private const int MaxEmbeddedDelta = 2048;
    private const int MaxEmbeddedBytes = 32768;
    private const int MaxPointerLength = 65536;
    private const string Domain = "douluo-local-checkpoint-v1";
    private const string HistoryDomain = "douluo-local-checkpoint-history-v3";
    internal const int HistoryGrowthThreshold = 128 * 1024 * 1024;
    private const string ArchiveDomain = "douluo-local-checkpoint-social-v2";

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Root(string Format, string Store, ulong Sequence, string Checkpoint, int CheckpointLength,
        string[] Deltas, string Snapshot, int SnapshotLength, string Signature,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, byte[]>? Embedded = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ArchiveParts? SocialArchive = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HistoryDictionary = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HistoryBaseLength = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PortableMinified = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ZoneCatalogEntry[]? HistoryZones = null);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record ArchiveParts(string Hot, string Cold, string Manifest, long CutoffMs);
    private sealed record Generation(Root Root, byte[] Wire, ReadOnlyMemory<byte> Snapshot, HistorySnapshotDictionary? Dictionary);
    private sealed record CompactionResult(Root? Checkpoint, ExceptionDispatchInfo? Failure);
    private sealed record Compaction(Root Origin, TaskCompletionSource<CompactionResult> Written);

    private readonly string _path;
    private readonly FormationReceiptAuthority _authority;
    private Generation _head;
    private Compaction? _prewrite;

    private SaveCheckpointStorage(string path, FormationReceiptAuthority authority, Generation head)
    {
        _path = path; _authority = authority; _head = head;
    }

    internal static bool IsPointer(ReadOnlySpan<byte> wire) => wire.StartsWith(Magic);

    internal static bool HasPointer(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> start = stackalloc byte[Magic.Length];
        return file.Length >= start.Length && file.ReadAtLeast(start, start.Length) == start.Length && IsPointer(start);
    }

    internal static SaveCheckpointStorage Open(string path, byte[] wire, FormationReceiptAuthority authority) =>
        new(path, authority, Materialize(path, wire, authority));

    internal static byte[] ValidatePublishedRoot(string logicalTarget, string pointerFile, FormationReceiptAuthority authority) =>
        Portable(Materialize(logicalTarget, ReadRootWire(pointerFile), authority));

    internal static byte[] HashValidatedPublishedRoot(string logicalTarget, string pointerFile, FormationReceiptAuthority authority)
    {
        using var hasher = new HashingWriteStream();
        WritePortable(Materialize(logicalTarget, ReadRootWire(pointerFile), authority), hasher);
        return hasher.GetHashBytes();
    }

    internal HistorySnapshotDictionary? HistoryDictionary => _head.Dictionary;

    private static byte[] Portable(Generation state) => state.Dictionary is { } dictionary
        ? LocalStore.ExpandHistorySnapshot(state.Snapshot, dictionary, state.Root.PortableMinified == true) : state.Snapshot.ToArray();

    private static void WritePortable(Generation state, Stream destination)
    {
        if (state.Dictionary is { } dictionary)
            LocalStore.ExpandHistorySnapshotToStream(state.Snapshot, dictionary, state.Root.PortableMinified == true, destination);
        else
            destination.Write(state.Snapshot.Span);
    }

    internal ReadOnlyMemory<byte> Snapshot => _head.Snapshot;

    internal byte[] Export()
    {
        CheckPublishedRoot();
        return Portable(Materialize(_path, _head.Wire, _authority));
    }

    internal (string Sha256, long Length, bool Minified) InspectExport()
    {
        CheckPublishedRoot();
        using var hasher = new HashingWriteStream();
        WritePortable(Materialize(_path, _head.Wire, _authority), hasher);
        return (hasher.GetHashHex(), hasher.BytesWritten, hasher.IsMinified);
    }

    internal (long Length, string Sha256) ExportToStream(Stream destination)
    {
        CheckPublishedRoot();
        using var hasher = new HashingWriteStream(destination);
        WritePortable(Materialize(_path, _head.Wire, _authority), hasher);
        return (hasher.BytesWritten, hasher.GetHashHex());
    }

    internal static byte[] StageActivation(string path, byte[] exactSnapshot, FormationReceiptAuthority authority)
    {
        var checkpoint = WriteSegment(path, exactSnapshot);
        return Seal(new Root(Domain, authority.StoreIdentity, 1, checkpoint, exactSnapshot.Length,
            [], checkpoint, exactSnapshot.Length, ""), authority);
    }

    // Called only under the single writer or complete group leases. Segments are installed
    // first; the existing single-root or cross-journal publisher commits the returned pointer.
    internal static byte[] StageHistoryRoot(string path, SaveCheckpointStorage? old, FormationReceiptAuthority authority,
        HistorySnapshotDictionary? dictionary, ReadOnlyMemory<byte> encoded, string portableSha, bool minified, ZoneCatalogEntry[]? zones)
    {
        var prior = old?._head.Root;
        var anchor = dictionary is null ? null : WriteSegment(path, dictionary.Wire);
        var digest = Hash(encoded.Span);
        // The historic v2 reader only reconstructs indented portable JSON. A restored
        // minified save has no old v2 encoding; unpack it as complete ordinary v1.
        var archive = (dictionary is not null || !minified) && prior?.SocialArchive is { } a ? WriteArchive(path, encoded, authority.StoreIdentity, a.CutoffMs, dictionary) : null;
        if (archive is null) _ = WriteSegment(path, encoded, digest);
        var format = dictionary is not null ? HistoryDomain : archive is not null ? ArchiveDomain : Domain;
        var root = new Root(format, authority.StoreIdentity, checked((prior?.Sequence ?? 0) + 1), digest, encoded.Length,
            [], digest, encoded.Length, "", SocialArchive: archive, HistoryDictionary: anchor,
            HistoryBaseLength: dictionary is null ? null : encoded.Length, PortableMinified: dictionary is not null && minified ? true : null, HistoryZones: dictionary is null ? null : zones ?? []);
        var wire = Seal(root, authority);
        using (var hasher = new HashingWriteStream())
        {
            WritePortable(Materialize(path, wire, authority), hasher);
            if (hasher.GetHashHex() != portableSha)
                throw new InvalidDataException("Staged history storage does not reproduce the exact current portable save.");
        }
        return wire;
    }

    internal static (long Growth, ZoneCatalogEntry[]? Zones) HistorySchedule(string path)
    {
        if (!HasPointer(path)) return (new FileInfo(path).Length, null);
        var authority = FormationReceiptPolicy.LoadAuthority(path)
            ?? throw new InvalidDataException("Checkpoint storage requires its independent formation authority.");
        var root = VerifyRoot(ReadRootWire(path), authority);
        return ((long)root.SnapshotLength - (root.HistoryBaseLength ?? 0), root.HistoryZones);
    }

    // Offline opt-in only: the caller acquires the writer leases, verifies the portable
    // backup, and publishes this returned root atomically (or via the existing cross intent).
    internal static byte[] StageSocialArchiveActivation(string path, string backedUpSnapshotSha256, TimeProvider clock)
    {
        var cutoffMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (cutoffMs <= 0) throw new InvalidDataException("Social archive cutoff requires a valid observed time.");
        var authority = FormationReceiptPolicy.LoadAuthority(path)
            ?? throw new InvalidDataException("Social archive requires the independent formation authority.");
        var old = HasPointer(path) ? Materialize(path, ReadRootWire(path), authority) : null;
        if (old?.Root.SocialArchive is { } previous && previous.CutoffMs >= cutoffMs)
            throw new InvalidDataException("Social archive cutoff must advance on an explicit refresh.");
        ReadOnlyMemory<byte> snapshot = old?.Snapshot ?? File.ReadAllBytes(path);
        var digest = Hash(snapshot.Span);
        var portable = old?.Dictionary is { } d ? LocalStore.ExpandHistorySnapshot(snapshot, d, old.Root.PortableMinified == true) : snapshot;
        if (!string.Equals(backedUpSnapshotSha256, Hash(portable.Span), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Social archive activation requires the exact backed-up portable snapshot SHA256.");
        _ = LocalStore.ValidateSnapshot(portable.Span, authority, requireAuthority: true);
        var parts = WriteArchive(path, snapshot, authority.StoreIdentity, cutoffMs, old?.Dictionary);
        var root = new Root(old?.Dictionary is null ? ArchiveDomain : HistoryDomain, authority.StoreIdentity, checked((old?.Root.Sequence ?? 0) + 1), digest, snapshot.Length,
            [], digest, snapshot.Length, "", SocialArchive: parts, HistoryDictionary: old?.Root.HistoryDictionary, HistoryBaseLength: old?.Root.HistoryBaseLength, PortableMinified: old?.Root.PortableMinified, HistoryZones: old?.Root.HistoryZones);
        var wire = Seal(root, authority);
        using (var hasher = new HashingWriteStream())
        {
            WritePortable(Materialize(path, wire, authority), hasher);
            if (hasher.GetHashHex() != backedUpSnapshotSha256.ToUpperInvariant())
                throw new InvalidDataException("Archived social mail did not reproduce the current portable snapshot.");
        }
        return wire;
    }

    internal void CheckPublishedRoot()
    {
        if (!ReadRootWire(_path).AsSpan().SequenceEqual(_head.Wire))
            throw new InvalidDataException("Published checkpoint root changed outside its open writer; close and reopen the complete store.");
    }

    internal void Publish(ReadOnlyMemory<byte> snapshot, WorldCommitTiming? timing)
    {
        CheckPublishedRoot();
        var next = Prepare(snapshot, allowEmbedded: true, timing);
        if (timing is not null) timing.Prepare += timing.Split();
        StoreSnapshotWrite.Publish(_path, create: false, file => file.Write(next.Wire));
        if (timing is not null) timing.Publish = timing.Split();
        _head = next;
    }

    internal Action Stage(string stage, ReadOnlyMemory<byte> snapshot)
    {
        CheckPublishedRoot();
        var next = Prepare(snapshot, allowEmbedded: false);
        using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(next.Wire);
            file.Flush(flushToDisk: true);
        }
        _ = HashValidatedPublishedRoot(_path, stage, _authority);
        return () => _head = next;
    }

    internal int Prune()
    {
        CheckPublishedRoot();
        if (_head.Root.SocialArchive is not null && _prewrite is not null)
            throw new InvalidOperationException("Reopen this store offline before pruning an archive with a reserved prewrite.");
        using (var hasher = new HashingWriteStream())
            WritePortable(Materialize(_path, _head.Wire, _authority), hasher);
        var active = ExternalSegments(_head.Root).ToHashSet(StringComparer.Ordinal);
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(OwnedSegmentDirectory(_path), "*.part"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!IsHash(name) || active.Contains(name)) continue;
            File.Delete(path);
            removed++;
        }
        return removed;
    }

    // Reserve under the home gate; the caller does the expensive flush after that gate is released.
    internal Action? ReserveCompaction()
    {
        var accepted = _head;
        if (accepted.Root.Deltas.Length < PrewriteFromDeltas || _prewrite is not null) return null;
        var plan = _prewrite = new(accepted.Root, new(TaskCreationOptions.RunContinuationsAsynchronously));
        return () =>
        {
            Root? checkpoint = null;
            ExceptionDispatchInfo? failure = null;
            try { checkpoint = WriteCheckpoint(accepted.Root, accepted.Snapshot); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { plan.Written.SetResult(new(checkpoint, failure)); }
            // An in-process diagnostic listener may use the store; release the ticket first.
            if (failure is not null) StoreCommitEvents.Log.PrewriteFailed(failure.SourceException);
        };
    }

    private Root Rebase(Root current, WorldCommitTiming? timing)
    {
        if (_prewrite is not { } plan) return current;
        var basis = plan.Origin;
        var sameBranch = current.Checkpoint == basis.Checkpoint && current.SocialArchive == basis.SocialArchive &&
            current.HistoryDictionary == basis.HistoryDictionary && current.HistoryBaseLength == basis.HistoryBaseLength &&
            current.Deltas.Length >= basis.Deltas.Length && current.Deltas.AsSpan(0, basis.Deltas.Length).SequenceEqual(basis.Deltas);
        var mustRebase = sameBranch && current.Deltas.Length == MaxDeltas;

        // The ticket only waits for immutable files and never needs to reacquire the home gate.
        Root? written = null;
        if (mustRebase || plan.Written.Task.IsCompleted)
        {
            var result = plan.Written.Task.GetAwaiter().GetResult();
            if (result.Failure is { } error)
            {
                _prewrite = null;
                error.Throw();
            }
            written = result.Checkpoint;
            if (!sameBranch) _prewrite = null;
        }
        if (!mustRebase) return current;

        var checkpoint = written ?? throw new InvalidDataException("A prewritten checkpoint did not produce its complete base.");
        _ = ReadCheckpoint(_path, checkpoint, HistoryDictionary);
        var suffix = current.Deltas[basis.Deltas.Length..];
        var embedded = current.Embedded?.Where(pair => suffix.Contains(pair.Key, StringComparer.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (timing is not null) timing.Rebased = true;
        return current with { Checkpoint = checkpoint.Checkpoint, CheckpointLength = checkpoint.CheckpointLength,
            SocialArchive = checkpoint.SocialArchive, Deltas = suffix, Embedded = embedded?.Count > 0 ? embedded : null };
    }

    private Root WriteCheckpoint(Root continuation, ReadOnlyMemory<byte> snapshot)
    {
        var archive = continuation.SocialArchive is { } prior
            ? WriteArchive(_path, snapshot, continuation.Store, prior.CutoffMs, HistoryDictionary)
            : null;
        if (archive is null) _ = WriteSegment(_path, snapshot, continuation.Snapshot);
        return continuation with { Checkpoint = continuation.Snapshot, CheckpointLength = continuation.SnapshotLength,
            Deltas = [], Embedded = null, SocialArchive = archive };
    }

    private static ArchiveParts WriteArchive(string path, ReadOnlyMemory<byte> snapshot, string store, long cutoffMs, HistorySnapshotDictionary? dictionary)
    {
        var archive = HistoryArchiveStorage.SplitSocialWithOptions(snapshot, store, cutoffMs, dictionary is null ? null : LocalStore.HistoryOptions(dictionary));
        return new(WriteSegment(path, archive.Hot), WriteSegment(path, archive.Cold),
            WriteSegment(path, archive.ManifestBytes), cutoffMs);
    }

    private Generation Prepare(ReadOnlyMemory<byte> snapshot, bool allowEmbedded, WorldCommitTiming? timing = null)
    {
        RequireCurrentSegments();
        var old = Rebase(_head.Root, timing);
        var digest = Hash(snapshot.Span);
        var next = old with { Sequence = checked(old.Sequence + 1), Snapshot = digest, SnapshotLength = snapshot.Length };
        if (old.Snapshot != digest)
        {
            var patch = old.Deltas.Length < MaxDeltas ? MakeDelta(_head.Snapshot.Span, old.Snapshot, snapshot.Span, digest) : null;
            var patchHash = patch is not null ? Hash(patch) : null;
            if (patch is null || old.Deltas.Contains(patchHash, StringComparer.Ordinal))
            {
                if (timing is not null) { timing.FullCheckpoint = true; timing.Prepare = timing.Split(); }
                next = WriteCheckpoint(next, snapshot);
                if (allowEmbedded && next.SocialArchive is not null) _ = ReadCheckpoint(_path, next, HistoryDictionary);
                if (timing is not null) timing.CheckpointIo = timing.Split();
            }
            else if (allowEmbedded && patch.Length <= MaxEmbeddedDelta &&
                (old.Embedded?.Values.Sum(value => value.Length) ?? 0) + patch.Length <= MaxEmbeddedBytes)
            {
                // The same atomic replacement commits both the small delta and its signed lineage.
                var embedded = old.Embedded is null ? new Dictionary<string, byte[]>(StringComparer.Ordinal) : new(old.Embedded, StringComparer.Ordinal);
                embedded.Add(patchHash!, patch);
                next = next with { Deltas = [..old.Deltas, patchHash!], Embedded = embedded };
            }
            else
                next = next with { Deltas = [..old.Deltas, WriteSegment(_path, patch, patchHash)] };
        }
        return new(next, Seal(next, _authority), snapshot, HistoryDictionary);
    }

    private static Root VerifyRoot(byte[] wire, FormationReceiptAuthority authority)
    {
        if (!IsPointer(wire) || wire.Length > MaxPointerLength)
            throw new InvalidDataException("Checkpoint root magic or size is invalid.");
        Root root;
        try { root = JsonSerializer.Deserialize<Root>(wire.AsSpan(Magic.Length)) ?? throw new InvalidDataException("Checkpoint root is null."); }
        catch (JsonException error) { throw new InvalidDataException("Checkpoint root is not valid JSON.", error); }
        var archiveValid = root.SocialArchive is { CutoffMs: > 0 } a && IsHash(a.Hot) && IsHash(a.Cold) && IsHash(a.Manifest);
        var formatValid = root.Format switch
        {
            Domain => root.SocialArchive is null && root.HistoryDictionary is null && root.HistoryBaseLength is null && root.PortableMinified is null && root.HistoryZones is null,
            ArchiveDomain => archiveValid && root.HistoryDictionary is null && root.HistoryBaseLength is null && root.PortableMinified is null && root.HistoryZones is null,
            HistoryDomain => IsHash(root.HistoryDictionary) && root.HistoryBaseLength > 0 && root.PortableMinified != false && root.HistoryZones is not null && (root.SocialArchive is null || archiveValid),
            _ => false,
        };
        if (!formatValid ||
            root.Store != authority.StoreIdentity || root.Sequence == 0 ||
            !IsHash(root.Checkpoint) || !IsHash(root.Snapshot) || !IsHash(root.Signature) ||
            root.CheckpointLength <= 0 || root.SnapshotLength <= 0 ||
            root.Deltas is null || root.Deltas.Length > MaxDeltas || (ulong)root.Deltas.Length >= root.Sequence ||
            root.Deltas.Any(hash => !IsHash(hash)) || root.Deltas.Distinct(StringComparer.Ordinal).Count() != root.Deltas.Length ||
            root.Embedded is { } embedded && (embedded.Count > root.Deltas.Length ||
                embedded.Any(row => !root.Deltas.Contains(row.Key, StringComparer.Ordinal) ||
                    row.Value is not { Length: > 0 and <= MaxEmbeddedDelta } || Hash(row.Value) != row.Key) ||
                embedded.Values.Sum(value => value.Length) > MaxEmbeddedBytes) ||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(root.Signature), Signature(root, authority)))
            throw new InvalidDataException("Checkpoint root does not match its independent signed authority or has invalid lineage.");
        return root;
    }

    private static Generation Materialize(string path, byte[] wire, FormationReceiptAuthority authority)
    {
        var root = VerifyRoot(wire, authority);
        var dictionary = root.HistoryDictionary is { } anchor ? HistorySnapshotDictionary.ParseOwned(ReadSegment(path, anchor)) : null;
        var full = ReadCheckpoint(path, root, dictionary);
        var hash = root.Checkpoint;
        foreach (var delta in root.Deltas)
        {
            var patch = root.Embedded?.GetValueOrDefault(delta) ?? ReadSegment(path, delta);
            (full, hash) = ApplyDelta(full, hash, patch);
        }
        if (full.Length != root.SnapshotLength || hash != root.Snapshot)
            throw new InvalidDataException("Checkpoint replay did not reconstruct the signed final snapshot.");
        return new(root, wire, full, dictionary);
    }

    private static byte[] Seal(Root value, FormationReceiptAuthority authority) =>
        [..Magic, ..JsonSerializer.SerializeToUtf8Bytes(value with { Signature = Convert.ToHexString(Signature(value, authority)) })];

    private static byte[] Signature(Root value, FormationReceiptAuthority authority) =>
        HMACSHA256.HashData(authority.SigningKey, JsonSerializer.SerializeToUtf8Bytes(value with { Signature = "" }));

    private static byte[] ReadRootWire(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > MaxPointerLength) throw new InvalidDataException("Published checkpoint root is larger than its format allows.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static string SegmentDirectory(string path) => path + ".segments";
    private static string OwnedSegmentDirectory(string path)
    {
        var directory = SegmentDirectory(path);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The checkpoint segment directory cannot redirect outside this save.");
        return directory;
    }

    private static string SegmentPath(string directory, string digest) => Path.Combine(directory, digest + ".part");

    private static IEnumerable<string> BaseSegments(Root root) => root.SocialArchive is { } archive
        ? [archive.Hot, archive.Cold, archive.Manifest]
        : [root.Checkpoint];

    private static IEnumerable<string> ExternalSegments(Root root) =>
        root.Deltas.Where(digest => root.Embedded?.ContainsKey(digest) != true).Concat(BaseSegments(root))
            .Concat(root.HistoryDictionary is { } anchor ? [anchor] : Array.Empty<string>());

    private static byte[] ReadCheckpoint(string path, Root root, HistorySnapshotDictionary? dictionary)
    {
        var full = root.SocialArchive is { } archive
            ? HistoryArchiveStorage.RestoreSocialWithOptions(new(ReadSegment(path, archive.Manifest), ReadSegment(path, archive.Hot),
                ReadSegment(path, archive.Cold)), root.Store, archive.CutoffMs, archive.Manifest,
                dictionary is null ? null : LocalStore.HistoryOptions(dictionary))
            : ReadSegment(path, root.Checkpoint);
        if (full.Length != root.CheckpointLength || root.SocialArchive is not null && Hash(full) != root.Checkpoint)
            throw new InvalidDataException("Checkpoint logical bytes differ from the signed base length or digest.");
        return full;
    }

    private void RequireCurrentSegments()
    {
        var directory = OwnedSegmentDirectory(_path);
        foreach (var digest in ExternalSegments(_head.Root))
        {
            if (!File.Exists(SegmentPath(directory, digest))) throw new InvalidDataException($"Required checkpoint segment is missing: {digest}.");
            // Do not publish a new reference to a damaged archive lineage; hash by stream,
            // rather than rehydrating the complete mailbox and receipt graph every commit.
            if (_head.Root.SocialArchive is not null && digest != _head.Root.HistoryDictionary) RequireSegmentDigest(directory, digest);
        }
    }
    private static void RequireSegmentDigest(string directory, string digest)
    {
        var file = SegmentPath(directory, digest);
        try
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A checkpoint segment cannot redirect outside this save.");
            using var stream = File.OpenRead(file);
            if (Convert.ToHexString(SHA256.HashData(stream)) != digest)
                throw new InvalidDataException($"Checkpoint segment hash mismatch: {digest}.");
        }
        catch (IOException error)
        {
            throw new InvalidDataException($"Required checkpoint segment is unreadable: {digest}.", error);
        }
    }

    private static string WriteSegment(string path, ReadOnlyMemory<byte> bytes, string? digest = null)
    {
        digest ??= Hash(bytes.Span);
        Directory.CreateDirectory(SegmentDirectory(path));
        var directory = OwnedSegmentDirectory(path);
        var target = SegmentPath(directory, digest);
        if (File.Exists(target)) RequireSegmentDigest(directory, digest);
        else StoreSnapshotWrite.Publish(target, create: true, file => file.Write(bytes.Span));
        return digest;
    }

    private static byte[] ReadSegment(string path, string digest)
    {
        byte[] bytes;
        try
        {
            var file = SegmentPath(OwnedSegmentDirectory(path), digest);
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A checkpoint segment cannot redirect outside this save.");
            bytes = File.ReadAllBytes(file);
        }
        catch (IOException error) { throw new InvalidDataException($"Required checkpoint segment is unreadable: {digest}.", error); }
        if (Hash(bytes) != digest) throw new InvalidDataException($"Checkpoint segment hash mismatch: {digest}.");
        return bytes;
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    // Canonical JSON has one base64 world per line. Keep the aligned encoding for ordinary updates.
    // A signed append can shift later lines; use the same patch format and size limit after re-aligning.
    private static byte[]? MakeDelta(ReadOnlySpan<byte> before, string parent, ReadOnlySpan<byte> after, string result)
    {
        using var bytes = new MemoryStream();
        using var delta = new BinaryWriter(bytes);
        delta.Write(Convert.FromHexString(parent));
        delta.Write(Convert.FromHexString(result));
        delta.Write(before.Length); delta.Write(after.Length); delta.Write(0);
        var count = EncodePatches(before, after, delta, realign: false);
        if (count == 0)
        {
            bytes.SetLength(DeltaHeader);
            count = EncodePatches(before, after, delta, realign: true);
            if (count == 0) return null;
        }
        bytes.Position = DeltaHeader - 4;
        delta.Write(count);
        return bytes.ToArray();
    }

    private static int EncodePatches(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, BinaryWriter delta, bool realign)
    {
        var oldOffset = 0;
        var target = after;
        var count = 0;
        // Bound lookahead over the whole snapshot, not just each unmatched line.
        long searchBudget = 8L * Math.Max(before.Length, after.Length);
        while (!before.IsEmpty || !target.IsEmpty)
        {
            if (!realign && (before.IsEmpty || target.IsEmpty)) return 0;
            var left = target.IsEmpty ? before : Line(before);
            var right = before.IsEmpty ? target : Line(target);
            if (!left.SequenceEqual(right))
            {
                if (realign && !left.IsEmpty && !right.IsEmpty &&
                    !Line(before[left.Length..]).SequenceEqual(Line(target[right.Length..])))
                {
                    var (removed, added) = FindAlignment(before, target, ref searchBudget);
                    var (oppositeAdded, oppositeRemoved) = FindAlignment(target, before, ref searchBudget);
                    if (oppositeAdded + oppositeRemoved != 0 &&
                        (removed + added == 0 || oppositeAdded + oppositeRemoved < removed + added))
                        (removed, added) = (oppositeRemoved, oppositeAdded);
                    if (removed + added != 0)
                    {
                        left = before[..removed];
                        right = target[..added];
                    }
                }

                var common = Math.Min(left.Length, right.Length);
                var start = 0; var end = 0;
                while (start < common && left[start] == right[start]) start++;
                while (end < common - start && left[^(end+1)] == right[^(end+1)]) end++;
                var replacement = right.Slice(start, right.Length - start - end);
                if (++count > MaxPatches || delta.BaseStream.Length + 12L + replacement.Length >= after.Length / 4) return 0;
                delta.Write(oldOffset + start); delta.Write(left.Length - start - end); delta.Write(replacement.Length);
                delta.Write(replacement);
            }
            oldOffset += left.Length;
            before = before[left.Length..];
            target = target[right.Length..];
        }
        return count;
    }

    // shortcut: nearby exact line anchors only; the existing full-checkpoint policy handles wider edits.
    private static (int Source, int Target) FindAlignment(ReadOnlySpan<byte> source, ReadOnlySpan<byte> target, ref long searchBudget)
    {
        const int distance = 64 * 1024;
        source = source[..Math.Min(source.Length, distance)];
        var skipped = 0;
        for (var line = 0; line < 4 && !source.IsEmpty && searchBudget > 0; line++)
        {
            var first = Line(source);
            var second = Line(source[first.Length..]);
            var length = first.Length + second.Length;
            var window = target[..(int)Math.Min(Math.Min(target.Length, distance), searchBudget)];
            if (!second.IsEmpty && second[^1] == (byte)'\n' && length >= 24 && length <= window.Length)
            {
                var anchor = source[..length];
                var offset = 0;
                while (offset + length <= window.Length)
                {
                    var found = window[offset..].IndexOf(anchor);
                    if (found < 0) break;
                    offset += found;
                    if (offset == 0 || window[offset - 1] == (byte)'\n')
                    {
                        searchBudget -= offset + length;
                        return (skipped, offset);
                    }
                    offset++;
                }
                searchBudget -= window.Length;
            }
            source = source[first.Length..];
            skipped += first.Length;
        }
        return default;
    }

    private static ReadOnlySpan<byte> Line(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)'\n');
        return end < 0 ? bytes : bytes[..(end+1)];
    }

    private static (byte[] Snapshot, string Hash) ApplyDelta(byte[] before, string parent, byte[] delta)
    {
        if (delta.Length < DeltaHeader || !delta.AsSpan(0, 32).SequenceEqual(Convert.FromHexString(parent)))
            throw new InvalidDataException("Checkpoint delta parent does not match its complete predecessor.");
        var result = Convert.ToHexString(delta.AsSpan(32, 32));
        var oldLength = BinaryPrimitives.ReadInt32LittleEndian(delta.AsSpan(64));
        var newLength = BinaryPrimitives.ReadInt32LittleEndian(delta.AsSpan(68));
        var count = BinaryPrimitives.ReadInt32LittleEndian(delta.AsSpan(72));
        if (oldLength != before.Length || newLength <= 0 || newLength > (long)oldLength + delta.Length || count is < 1 or > MaxPatches)
            throw new InvalidDataException("Checkpoint delta header is invalid.");
        var after = new byte[newLength];
        var read = 0; var written = 0; var pos = DeltaHeader;
        for (var i = 0; i < count; i++)
        {
            if (delta.Length - pos < 12) throw new InvalidDataException("Checkpoint delta patch is truncated.");
            var start = BinaryPrimitives.ReadInt32LittleEndian(delta.AsSpan(pos));
            var removed = BinaryPrimitives.ReadInt32LittleEndian(delta.AsSpan(pos+4));
            var added = BinaryPrimitives.ReadInt32LittleEndian(delta.AsSpan(pos+8));
            pos += 12;
            if (start < read || start > before.Length || removed < 0 || removed > before.Length-start ||
                added < 0 || added > delta.Length-pos || (long)start-read+added > after.Length-written)
                throw new InvalidDataException("Checkpoint delta has an overlapping or out-of-bounds edit.");
            before.AsSpan(read, start-read).CopyTo(after.AsSpan(written));
            written += start-read;
            delta.AsSpan(pos, added).CopyTo(after.AsSpan(written));
            written += added; pos += added; read = start+removed;
        }
        if (pos != delta.Length || before.Length-read != after.Length-written)
            throw new InvalidDataException("Checkpoint delta contains trailing bytes or a partial replacement.");
        before.AsSpan(read).CopyTo(after.AsSpan(written));
        if (Hash(after) != result) throw new InvalidDataException("Checkpoint delta result hash differs from its recorded snapshot.");
        return (after, result);
    }

    private sealed class HashingWriteStream(Stream? inner = null) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _length;
        private byte _secondByte;
        public long BytesWritten => _length;
        public bool IsMinified => _length > 1 && _secondByte == (byte)'"';
        public byte[] GetHashBytes() => _hash.GetCurrentHash();
        public string GetHashHex() => Convert.ToHexString(_hash.GetCurrentHash());
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() => inner?.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty) return;
            if (_length == 0 && buffer.Length > 1) _secondByte = buffer[1];
            else if (_length == 1) _secondByte = buffer[0];
            _length += buffer.Length;
            _hash.AppendData(buffer);
            inner?.Write(buffer);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
