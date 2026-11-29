using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace LocalEdition.Server;

// The running SHA-256 never consumes the terminating array delimiter. Only its
// short-lived duplicate receives that byte and is finalized.
[SupportedOSPlatform("windows")]
internal sealed class WindowsReceiptSha256 : IDisposable
{
    private readonly AlgorithmHandle _algorithm;
    private readonly HashHandle _hash;

    private const uint HmacFlag = 0x00000008;

    internal WindowsReceiptSha256() : this(null) { }

    internal WindowsReceiptSha256(byte[]? key)
    {
        var status = BCryptOpenAlgorithmProvider(out var algorithm, "SHA256", null, key is null ? 0 : HmacFlag);
        _algorithm = RequireHandle(status, algorithm, nameof(BCryptOpenAlgorithmProvider));
        try
        {
            status = BCryptCreateHash(_algorithm, out var hash, IntPtr.Zero, 0, key, key?.Length ?? 0, 0);
            _hash = RequireHandle(status, hash, nameof(BCryptCreateHash));
        }
        catch
        {
            _algorithm.Dispose();
            throw;
        }
    }

    internal void Append(ReadOnlySpan<byte> bytes) => Append(_hash, bytes);

    internal string FinishArrayPrefix()
    {
        using var fork = Duplicate();
        Append(fork, "]"u8);
        Span<byte> digest = stackalloc byte[32];
        Finish(fork, digest);
        return Convert.ToHexString(digest);
    }

    internal byte[] FinishFork(ReadOnlySpan<byte> delimiter, ReadOnlySpan<byte> suffix)
    {
        using var fork = Duplicate();
        Append(fork, delimiter);
        Append(fork, suffix);
        var digest = new byte[32];
        Finish(fork, digest);
        return digest;
    }

    internal byte[] Finish()
    {
        var digest = new byte[32];
        Finish(_hash, digest);
        return digest;
    }

    private HashHandle Duplicate()
    {
        var status = BCryptDuplicateHash(_hash, out var duplicate, IntPtr.Zero, 0, 0);
        return RequireHandle(status, duplicate, nameof(BCryptDuplicateHash));
    }

    private static void Append(HashHandle hash, ReadOnlySpan<byte> bytes)
    {
        if (!bytes.IsEmpty)
            CheckStatus(BCryptHashData(hash, in MemoryMarshal.GetReference(bytes), bytes.Length, 0), nameof(BCryptHashData));
    }

    private static void Finish(HashHandle hash, Span<byte> digest) =>
        CheckStatus(BCryptFinishHash(hash, ref MemoryMarshal.GetReference(digest), digest.Length, 0), nameof(BCryptFinishHash));

    public void Dispose()
    {
        _hash.Dispose();
        _algorithm.Dispose();
    }

    private static T RequireHandle<T>(int status, T handle, string operation) where T : SafeHandle
    {
        if (status == 0) return handle;
        handle.Dispose();
        throw StatusError(status, operation);
    }

    private static void CheckStatus(int status, string operation)
    {
        if (status != 0)
            throw StatusError(status, operation);
    }

    private static CryptographicException StatusError(int status, string operation) =>
        new($"{operation} failed with NTSTATUS 0x{unchecked((uint)status):X8}.");

    private sealed class AlgorithmHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => BCryptCloseAlgorithmProvider(handle, 0) == 0;
    }

    private sealed class HashHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => BCryptDestroyHash(handle) == 0;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int BCryptOpenAlgorithmProvider(out AlgorithmHandle algorithm, string algorithmId, string? implementation, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptCloseAlgorithmProvider(IntPtr algorithm, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptCreateHash(AlgorithmHandle algorithm, out HashHandle hash, IntPtr hashObject, int hashObjectLength,
        [In] byte[]? secret, int secretLength, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptDuplicateHash(HashHandle hash, out HashHandle duplicate, IntPtr hashObject, int hashObjectLength, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptHashData(HashHandle hash, in byte input, int inputLength, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptFinishHash(HashHandle hash, ref byte output, int outputLength, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("bcrypt.dll", ExactSpelling = true)]
    private static extern int BCryptDestroyHash(IntPtr hash);
}
