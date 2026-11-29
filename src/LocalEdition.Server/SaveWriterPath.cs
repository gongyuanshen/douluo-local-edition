using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LocalEdition.Server;

internal static class SaveWriterPath
{
    internal static void RequireNamedFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; } // A writer lease can precede creation.
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException($"A save writer requires a regular file at its own name: {path}");
        if (!OperatingSystem.IsWindows()) return;

        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(handle, out var information))
            throw new IOException($"Cannot verify save file links: {path}", new Win32Exception(Marshal.GetLastWin32Error()));
        if (information.NumberOfLinks != 1)
            throw new InvalidDataException($"A save writer requires a single file link: {path}");
        var longPath = new StringBuilder(32768);
        var length = GetLongPathName(path, longPath, (uint)longPath.Capacity);
        if (length == 0 || length >= longPath.Capacity)
            throw new IOException($"Cannot resolve the save file name: {path}", new Win32Exception(Marshal.GetLastWin32Error()));
        if (!string.Equals(Path.GetFileName(longPath.ToString()), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"A save writer requires the long file name: {path}");
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInformation
    {
        // BY_HANDLE_FILE_INFORMATION: ten DWORDs precede nNumberOfLinks.
        [FieldOffset(40)] public uint NumberOfLinks;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint size);
}
