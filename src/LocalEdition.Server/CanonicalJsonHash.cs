using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

internal static class CanonicalJsonHash
{
    internal static byte[] Finish<T>(IncrementalHash hash, T value, JsonSerializerOptions? options = null)
    {
        Append(hash, value, options);
        return hash.GetHashAndReset();
    }

    internal static void Append<T>(IncrementalHash hash, T value, JsonSerializerOptions? options = null,
        IncrementalHash? second = null, bool leaveArrayOpen = false) =>
        Append(new ManagedTarget(hash, second), value, options, leaveArrayOpen);

    internal static void Append<TTarget, T>(TTarget target, T value, JsonSerializerOptions? options = null, bool leaveArrayOpen = false)
        where TTarget : struct, ITarget
    {
        using var sink = new SignatureBufferWriter<TTarget>(target, leaveArrayOpen);
        // Match the bytes the serializer writes with the same options.
        using var writer = new Utf8JsonWriter(sink, new JsonWriterOptions
        {
            Encoder = options?.Encoder,
            Indented = options?.WriteIndented ?? false,
            MaxDepth = options is { MaxDepth: > 0 } ? options.MaxDepth : 64,
            SkipValidation = true
        });
        JsonSerializer.Serialize(writer, value, options);
        writer.Flush();
        if (leaveArrayOpen && sink.Last != ']')
            throw new InvalidDataException("Canonical receipt registry must end with its closing array delimiter.");
    }

    internal delegate void AppendBytes(ReadOnlySpan<byte> bytes);

    internal interface ITarget
    {
        void Append(ReadOnlySpan<byte> bytes);
    }

    internal readonly struct ManagedTarget(IncrementalHash hash, IncrementalHash? second) : ITarget
    {
        public void Append(ReadOnlySpan<byte> bytes)
        {
            hash.AppendData(bytes);
            second?.AppendData(bytes);
        }
    }

    internal readonly struct NativeTarget(AppendBytes append) : ITarget
    {
        public void Append(ReadOnlySpan<byte> bytes) => append(bytes);
    }

    private sealed class SignatureBufferWriter<TTarget>(TTarget target, bool leaveArrayOpen) : IBufferWriter<byte>, IDisposable
        where TTarget : struct, ITarget
    {
        private byte[]? buffer;
        internal int Last { get; private set; } = -1;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (sizeHint < 0) throw new ArgumentOutOfRangeException(nameof(sizeHint));
            int required = Math.Max(1, sizeHint); // IBufferWriter requires nonempty memory even for a zero hint.
            if (buffer is null || buffer.Length < required)
            {
                if (buffer is not null)
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                    buffer = null;
                }
                buffer = ArrayPool<byte>.Shared.Rent(required);
            }
            return buffer;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public void Advance(int count)
        {
            if (buffer is null || (uint)count > (uint)buffer.Length) throw new ArgumentOutOfRangeException(nameof(count));
            if (count == 0) return;
            var bytes = buffer.AsSpan(0, count);
            if (leaveArrayOpen)
            {
                if (Last >= 0)
                {
                    Span<byte> previous = stackalloc byte[1];
                    previous[0] = (byte)Last;
                    Append(previous);
                }
                // Retain exactly one byte across writer flushes, not the full registry.
                Last = bytes[^1];
                bytes = bytes[..^1];
            }
            Append(bytes);
        }

        private void Append(ReadOnlySpan<byte> bytes) => target.Append(bytes);

        public void Dispose()
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                buffer = null;
            }
        }
    }
}
