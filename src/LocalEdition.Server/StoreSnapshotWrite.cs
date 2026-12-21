using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LocalEdition.Server;

internal static class StoreSnapshotWrite
{
    internal static void Publish(string path, bool create, Action<FileStream> write) =>
        PublishCore(path, create, write, verifyBeforeDurableCreate: null);

    internal static void PublishDurableCreate(string path, Action<FileStream> write, Action<FileStream> verify) =>
        PublishCore(path, create: true, write, verify);

    private static void PublishCore(string path, bool create, Action<FileStream> write, Action<FileStream>? verifyBeforeDurableCreate)
    {
        var pending = path + ".pending-" + Guid.NewGuid().ToString("N");
        var owned = false;
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew,
                verifyBeforeDurableCreate is null ? FileAccess.Write : FileAccess.ReadWrite, FileShare.None,
                bufferSize: 64 * 1024))
            {
                owned = true;
                write(file);
                file.Flush(flushToDisk: true);
                if (verifyBeforeDurableCreate is not null)
                {
                    file.Position = 0;
                    verifyBeforeDurableCreate(file);
                }
            }
            if (create) PublishNew(pending, path, verifyBeforeDurableCreate is not null);
            else StoreWriteRetry.Replace(path, () => File.Replace(pending, path, destinationBackupFileName: null));
        }
        catch (Exception error)
        {
            if (owned) DeleteAfterFailure(pending, error);
            throw;
        }
    }

    internal static void PublishNew(string pending, string path, bool writeThrough)
    {
        if (!writeThrough)
        {
            File.Move(pending, path, overwrite: false);
            return;
        }
        // Both paths were chosen in the same directory. Never copy or replace an existing file.
        const uint moveFileWriteThrough = 8;
        if (!MoveFileEx(Extended(pending), Extended(path), moveFileWriteThrough))
            throw new IOException($"Write-through move failed: {pending} -> {path}", new Win32Exception(Marshal.GetLastWin32Error()));

        static string Extended(string name) => name.StartsWith(@"\\?\", StringComparison.Ordinal) ? name : @"\\?\" + name;
    }

    internal static void RepublishUnreferenced(string path, Action<FileStream> verify)
    {
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            verify(file);
            file.Flush(flushToDisk: true);
        }
        // Rename the same file to preserve its ACL, rather than replacing it with a new inode.
        // If the second move fails, retain the unreferenced stage; no signed root points to it.
        var staged = path + ".orphan-" + Guid.NewGuid().ToString("N");
        PublishNew(path, staged, writeThrough: true);
        PublishNew(staged, path, writeThrough: true);
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);

    internal static void DeleteAfterFailure(string ownedPath, Exception error)
    {
        try { File.Delete(ownedPath); }
        // Preserve the write exception's original type so the caller can still classify it.
        catch (Exception cleanupError) { error.Data["Save cleanup failed: " + ownedPath] = cleanupError; }
    }
}
