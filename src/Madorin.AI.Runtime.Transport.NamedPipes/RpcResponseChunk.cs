using System.Buffers.Binary;

namespace Madorin.AI.Runtime.Transport.NamedPipes;

internal readonly record struct RpcResponseChunk(long Id, int TotalBytes, int Offset, ReadOnlyMemory<byte> Data)
{
    internal const int HeaderBytes = 20;
    internal const int MaxResponseBytes = 64 * 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "MRC1"u8;

    public byte[] Encode()
    {
        var frame = new byte[HeaderBytes + Data.Length];
        Magic.CopyTo(frame);
        BinaryPrimitives.WriteInt64BigEndian(frame.AsSpan(4), Id);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(12), TotalBytes);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(16), Offset);
        Data.Span.CopyTo(frame.AsSpan(HeaderBytes));
        return frame;
    }

    public static bool TryDecode(ReadOnlyMemory<byte> frame, out RpcResponseChunk chunk)
    {
        chunk = default;
        var bytes = frame.Span;
        if (!bytes.StartsWith(Magic))
        {
            return false;
        }

        if (bytes.Length <= HeaderBytes)
        {
            throw new InvalidDataException("The RPC response chunk is truncated.");
        }

        var total = BinaryPrimitives.ReadInt32BigEndian(bytes[12..]);
        var offset = BinaryPrimitives.ReadInt32BigEndian(bytes[16..]);
        var data = frame[HeaderBytes..];
        if (total is <= 0 or > MaxResponseBytes || offset < 0 || offset > total - data.Length)
        {
            throw new InvalidDataException("The RPC response chunk is outside its size limit.");
        }

        chunk = new RpcResponseChunk(BinaryPrimitives.ReadInt64BigEndian(bytes[4..]), total, offset, data);
        return true;
    }
}
