using System.Globalization;
using System.Security.Cryptography;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record SaveRoleOverview(string AccountId, string Username, string RoleName,
    string Level, string Experience, string HeroCount, string ItemStackCount);
public sealed record SaveOverview(int SchemaVersion, string Bytes, string Sha256,
    string AccountCount, string RoleCount, string OperationCount, IReadOnlyList<SaveRoleOverview> Roles);
public sealed record SaveBackupInfo(string BackupId, string CreatedAtUtc, int SchemaVersion,
    string Bytes, string Sha256, string AccountCount, string RoleCount, string OperationCount);

public sealed class SaveManagement(LocalStore store, string backupRoot, TimeProvider clock)
{
    private readonly string _backupRoot = Path.GetFullPath(backupRoot);

    public SaveOverview Overview() {var snapshot=store.ExportSnapshot();return DescribeSnapshot(snapshot,store.ValidateOwnedSnapshot(snapshot));}

    public SaveBackupInfo CreateBackup()
    {
        var snapshot = store.ExportBackupSnapshot();
        var overview = DescribeSnapshot(snapshot,store.ValidateOwnedSnapshot(snapshot));
        var path=WriteExactBackup(snapshot,_backupRoot,clock.GetUtcNow());
        var complete=false;
        try
        {
            store.CopyFormationAuthorityTo(path);complete=true;return BackupInfo(path,overview);
        }
        finally
        {
            if(!complete)File.Delete(path);
        }
    }

    public IReadOnlyList<SaveBackupInfo> ListBackups()
    {
        if (!Directory.Exists(_backupRoot)) return [];
        return Directory.EnumerateFiles(_backupRoot, "*.json").OrderDescending(StringComparer.Ordinal)
            .Select(path => BackupInfo(path, DescribeSnapshot(File.ReadAllBytes(path),LocalStore.Open(path).Read()))).ToArray();
    }

    public byte[] ReadBackup(string backupId)
    {
        var snapshot = File.ReadAllBytes(RequireBackupPath(backupId));
        _ = LocalStore.Open(RequireBackupPath(backupId));
        return snapshot;
    }

    public SaveBackupDownload DownloadBackup(string backupId) =>
        new(Path.ChangeExtension(backupId, ".zip"), SaveBackupPackage.Create(RequireBackupPath(backupId)));

    public SaveOverview CheckBackup(string backupId) => DescribeSnapshot(File.ReadAllBytes(RequireBackupPath(backupId)),LocalStore.Open(RequireBackupPath(backupId)).Read());

    internal static SaveOverview DescribeSnapshot(byte[] snapshot)
    {
        var data = LocalStore.ValidateSnapshot(snapshot);
        return DescribeSnapshot(snapshot,data);
    }
    internal static SaveOverview DescribeSnapshot(byte[] snapshot,SaveData data)
    {
        var roles = data.Accounts.Where(account => account.World is not null).Select(account =>
        {
            var world = EnterWorldResponse.Parser.ParseFrom(account.World!);
            return new SaveRoleOverview(Number(account.AccountId), account.Username, world.Profile.Baseline.Role.Name,
                Number(world.Profile.Baseline.Role.Level), Number(world.Profile.Baseline.Experience),
                Number((ulong)world.Heroes.Sum(block => block.BaselineChunk.Heroes.Count)),
                Number((ulong)world.Inventory.Baseline.Items.Count));
        }).ToArray();
        return new(data.SchemaVersion, Number((ulong)snapshot.Length),
            Convert.ToHexString(SHA256.HashData(snapshot)).ToLowerInvariant(), Number((ulong)data.Accounts.Count),
            Number((ulong)roles.Length), Number((ulong)data.Operations.Count), roles);
    }

    internal static string WriteExactBackup(byte[] snapshot,string backupRoot,DateTimeOffset now)
    {
        var root=Path.GetFullPath(backupRoot);Directory.CreateDirectory(root);
        var path=Path.Combine(root,$"save-{now:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}.json");
        using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        file.Write(snapshot);file.Flush(flushToDisk:true);return path;
    }

    private string RequireBackupPath(string backupId)
    {
        if (string.IsNullOrWhiteSpace(backupId) || backupId != Path.GetFileName(backupId) ||
            !backupId.EndsWith(".json", StringComparison.Ordinal) || backupId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Backup ID must be a JSON file name within the backup directory.", nameof(backupId));
        var path = Path.GetFullPath(Path.Combine(_backupRoot, backupId));
        if (!string.Equals(Path.GetDirectoryName(path), _backupRoot, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Backup ID leaves the configured backup directory.", nameof(backupId));
        return path;
    }

    private static SaveBackupInfo BackupInfo(string path, SaveOverview overview) =>
        new(Path.GetFileName(path), File.GetCreationTimeUtc(path).ToString("O", CultureInfo.InvariantCulture),
            overview.SchemaVersion, overview.Bytes, overview.Sha256, overview.AccountCount,
            overview.RoleCount, overview.OperationCount);

    private static string Number(ulong value) => value.ToString(CultureInfo.InvariantCulture);
}
