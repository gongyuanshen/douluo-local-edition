using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record SaveBackupDownload(string FileName, byte[] Content);
internal sealed record SaveBackupManifest(int SchemaVersion, string SaveFile, string SaveSha256,
    string? AuthorityFile, string? AuthoritySha256);

internal static class SaveBackupPackage
{
    private const string ManifestName = "backup-manifest.json";
    private const string SaveName = "local-save.json";
    private const string AuthorityName = SaveName + FormationReceiptPolicy.AuthoritySuffix;
    private static readonly JsonSerializerOptions ManifestJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal static byte[] Create(string path)
    {
        var store = LocalStore.Open(path);
        var snapshot = store.ExportPersistedSnapshot();
        var data = store.ValidateOwnedSnapshot(snapshot);
        byte[]? authority = null;
        if (data.FormationReceiptRulesVersion is not null)
            authority = File.ReadAllBytes(path + FormationReceiptPolicy.AuthoritySuffix);
        var manifest = new SaveBackupManifest(1, SaveName, Hash(snapshot),
            authority is null ? null : AuthorityName, authority is null ? null : Hash(authority));
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, ManifestName, JsonSerializer.SerializeToUtf8Bytes(manifest));
            Write(archive, SaveName, snapshot);
            if (authority is not null) Write(archive, AuthorityName, authority);
        }
        return output.ToArray();
    }

    internal static ExtractedSaveBackup Extract(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var names = archive.Entries.Select(entry => entry.FullName).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || !names.Contains(ManifestName, StringComparer.Ordinal))
            throw new InvalidDataException("Complete backup package has duplicate entries or no manifest.");
        var manifest = JsonSerializer.Deserialize<SaveBackupManifest>(Read(archive, ManifestName), ManifestJson)
            ?? throw new InvalidDataException("Complete backup package manifest is null.");
        if (manifest.SchemaVersion != 1 || manifest.SaveFile != SaveName ||
            manifest.AuthorityFile is not null && manifest.AuthorityFile != AuthorityName ||
            (manifest.AuthorityFile is null) != (manifest.AuthoritySha256 is null))
            throw new InvalidDataException("Complete backup package has an invalid version or file identity.");
        string[] expected = manifest.AuthorityFile is null ? [ManifestName, SaveName] : [ManifestName, SaveName, AuthorityName];
        if (!names.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Complete backup package has missing or unexpected files; no entry was extracted.");
        var snapshot = Read(archive, SaveName);
        if (Hash(snapshot) != manifest.SaveSha256)
            throw new InvalidDataException("Complete backup JSON differs from its recorded SHA256.");
        byte[]? authority = null;
        if (manifest.AuthorityFile is not null)
        {
            authority = Read(archive, AuthorityName);
            if (Hash(authority) != manifest.AuthoritySha256)
                throw new InvalidDataException("Complete backup authority differs from its recorded SHA256.");
        }
        var extracted = new ExtractedSaveBackup();
        try
        {
            WriteNew(extracted.SavePath, snapshot);
            if (authority is not null) WriteNew(extracted.SavePath + FormationReceiptPolicy.AuthoritySuffix, authority);
            _ = LocalStore.Open(extracted.SavePath);
            return extracted;
        }
        catch
        {
            extracted.Dispose();
            throw;
        }
    }

    private static byte[] Read(ZipArchive archive, string name)
    { using var input = archive.Entries.Single(entry => entry.FullName == name).Open(); using var output = new MemoryStream(); input.CopyTo(output); return output.ToArray(); }
    private static void Write(ZipArchive archive, string name, byte[] body)
    { var entry = archive.CreateEntry(name, CompressionLevel.Optimal); entry.LastWriteTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero); using var stream = entry.Open(); stream.Write(body); }
    private static void WriteNew(string path, byte[] body)
    { using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); stream.Write(body); stream.Flush(flushToDisk: true); }
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
}

internal sealed class ExtractedSaveBackup : IDisposable
{
    private readonly string _parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    private readonly string _directory;
    internal string SavePath { get; }
    internal ExtractedSaveBackup()
    {
        _directory = Path.Combine(_parent, "huanghun-save-package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        SavePath = Path.Combine(_directory, "local-save.json");
    }
    public void Dispose()
    {
        var directory = Path.GetFullPath(_directory);
        if (!string.Equals(Path.GetDirectoryName(directory), _parent, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(directory).StartsWith("huanghun-save-package-", StringComparison.Ordinal))
            throw new InvalidOperationException("Backup package cleanup escaped its owned temporary directory.");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
