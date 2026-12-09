using System.Buffers;
using Google.Protobuf;

namespace Contracts;

/// <summary>
/// A serialized message held in a pooled array. Dispose returns the array to the pool.
/// <para>
/// Deliberately a <c>ref struct</c>: it must not be captured, boxed, stored in a field or held
/// across an await, because the array underneath is borrowed. The compiler enforces that, which is
/// stronger than a comment asking callers to be careful.
/// </para>
/// </summary>
public readonly ref struct PooledMessage : IDisposable
{
    private readonly byte[] _array;

    internal PooledMessage(byte[] array, int length)
    {
        _array = array;
        Length = length;
    }

    /// <summary>Serialized length in bytes. The pooled array may be longer.</summary>
    public int Length { get; }

    /// <summary>The serialized bytes. Valid only until <see cref="Dispose"/>.</summary>
    public ReadOnlySpan<byte> Span => _array.AsSpan(0, Length);

    /// <summary>Returns the borrowed array to the pool.</summary>
    public void Dispose() => ArrayPool<byte>.Shared.Return(_array);
}

/// <summary>
/// Serialization helpers with pooled buffers, per <c>PLAN.md</c> 0.4: "no per-message allocations
/// on hot paths". A telemetry publisher runs per region per interval at up to 1,000,000 homes, so
/// the usual <c>ToByteArray()</c> would hand the GC a fresh array per message.
/// </summary>
public static class MessageSerializer
{
    /// <summary>
    /// Serializes into an array rented from <see cref="ArrayPool{T}.Shared"/>. The caller owns the
    /// result and must dispose it - preferably with <c>using</c>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    public static PooledMessage Serialize(IMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        int size = message.CalculateSize();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(size);

        // Write into exactly the first `size` bytes; the rented array is usually larger and its
        // tail is undefined, which is why Span is length-limited above.
        message.WriteTo(buffer.AsSpan(0, size));
        return new PooledMessage(buffer, size);
    }

    /// <summary>
    /// Parses a message, turning malformed input into a <see cref="ContractFormatException"/>
    /// rather than letting a protobuf-specific exception escape the contract boundary.
    /// <para>
    /// <c>PLAN.md</c> 0.4 requires that random and truncated bytes never crash the deserializer and
    /// produce a clear error, which is what this wrapper is for.
    /// </para>
    /// </summary>
    /// <exception cref="ContractFormatException">The bytes are not a valid message.</exception>
    public static T Parse<T>(MessageParser<T> parser, ReadOnlySpan<byte> bytes)
        where T : IMessage<T>
    {
        ArgumentNullException.ThrowIfNull(parser);

        try
        {
            return parser.ParseFrom(bytes);
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new ContractFormatException(
                $"Not a valid {typeof(T).Name}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Non-throwing parse, for a subscriber that must survive a malformed publish without
    /// unwinding. Returns false and leaves <paramref name="message"/> null on bad input.
    /// </summary>
    public static bool TryParse<T>(MessageParser<T> parser, ReadOnlySpan<byte> bytes, out T? message)
        where T : IMessage<T>
    {
        ArgumentNullException.ThrowIfNull(parser);

        try
        {
            message = parser.ParseFrom(bytes);
            return true;
        }
        catch (InvalidProtocolBufferException)
        {
            message = default;
            return false;
        }
    }
}

/// <summary>
/// Thrown when bytes on a contract topic are not a valid message. Keeps
/// <c>InvalidProtocolBufferException</c> from leaking out of <c>Contracts</c>, so callers do not
/// take a compile-time dependency on the wire library.
/// </summary>
public sealed class ContractFormatException : Exception
{
    /// <summary>Creates an instance.</summary>
    public ContractFormatException()
    {
    }

    /// <summary>Creates an instance with a message.</summary>
    public ContractFormatException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an instance with a message and inner exception.</summary>
    public ContractFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
