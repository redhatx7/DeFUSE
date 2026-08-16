using System.Buffers.Binary;
using DeFUSE.Abi;

namespace DeFUSE.Tests;

/// <summary>
/// Verifies the exact bytes of a reply as the kernel would receive them.
/// </summary>
public class ReplyFramingTests
{
    private const int HeaderSize = 16;

    [Fact]
    public void SuccessReplyFramesHeaderThenPayload()
    {
        using var pipe = new PipeChannel();

        ReadOnlySpan<byte> payload = [1, 2, 3, 4, 5, 6, 7, 8];
        pipe.Channel.WriteReply(unique: 0xDEADBEEF, errno: 0, payload);

        var written = pipe.ReadWritten();

        Assert.Equal(HeaderSize + 8, written.Length);
        Assert.Equal((uint)(HeaderSize + 8), BinaryPrimitives.ReadUInt32LittleEndian(written.AsSpan(0, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(written.AsSpan(4, 4)));
        Assert.Equal(0xDEADBEEFul, BinaryPrimitives.ReadUInt64LittleEndian(written.AsSpan(8, 8)));
        Assert.Equal(payload.ToArray(), written[HeaderSize..]);
    }

    /// <summary>
    /// The error field carries a <b>negative</b> errno, and the value must be the one passed in.
    /// </summary>
    /// <remarks>
    /// This is the direct regression for the previous implementation, which took an
    /// <c>errno</c> parameter and then hardcoded <c>Error = 0</c> — so every failure was reported
    /// to the kernel as a success.
    /// </remarks>
    [Theory]
    [InlineData(Errno.ENOENT)]
    [InlineData(Errno.ENOSYS)]
    [InlineData(Errno.EACCES)]
    [InlineData(Errno.EIO)]
    public void ErrorReplyCarriesTheNegatedErrno(int errno)
    {
        using var pipe = new PipeChannel();

        pipe.Channel.WriteReply(unique: 42, errno, ReadOnlySpan<byte>.Empty);

        var written = pipe.ReadWritten();
        Assert.Equal(-errno, BinaryPrimitives.ReadInt32LittleEndian(written.AsSpan(4, 4)));
    }

    /// <summary>An error reply is a bare header: the protocol allows it no payload.</summary>
    [Fact]
    public void ErrorReplyDropsAnyPayloadAndIsExactlySixteenBytes()
    {
        using var pipe = new PipeChannel();

        ReadOnlySpan<byte> payload = [9, 9, 9, 9];
        pipe.Channel.WriteReply(unique: 7, Errno.ENOENT, payload);

        var written = pipe.ReadWritten();

        Assert.Equal(HeaderSize, written.Length);
        Assert.Equal((uint)HeaderSize, BinaryPrimitives.ReadUInt32LittleEndian(written.AsSpan(0, 4)));
    }

    [Fact]
    public void EmptySuccessReplyIsExactlySixteenBytes()
    {
        using var pipe = new PipeChannel();

        pipe.Channel.WriteReply(unique: 5, errno: 0, ReadOnlySpan<byte>.Empty);

        var written = pipe.ReadWritten();

        Assert.Equal(HeaderSize, written.Length);
        Assert.Equal((uint)HeaderSize, BinaryPrimitives.ReadUInt32LittleEndian(written.AsSpan(0, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(written.AsSpan(4, 4)));
    }

    /// <summary>
    /// Each reply must be a single message, so consecutive replies appear back to back with the
    /// declared length delimiting them.
    /// </summary>
    [Fact]
    public void ConsecutiveRepliesRemainSeparatelyFramed()
    {
        using var pipe = new PipeChannel();

        pipe.Channel.WriteReply(1, 0, new byte[] { 0xAA });
        pipe.Channel.WriteReply(2, Errno.ENOENT, ReadOnlySpan<byte>.Empty);

        var written = pipe.ReadWritten();

        var firstLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(written.AsSpan(0, 4));
        Assert.Equal(HeaderSize + 1, firstLength);
        Assert.Equal(1ul, BinaryPrimitives.ReadUInt64LittleEndian(written.AsSpan(8, 8)));

        var second = written.AsSpan(firstLength);
        Assert.Equal((uint)HeaderSize, BinaryPrimitives.ReadUInt32LittleEndian(second[..4]));
        Assert.Equal(-Errno.ENOENT, BinaryPrimitives.ReadInt32LittleEndian(second.Slice(4, 4)));
        Assert.Equal(2ul, BinaryPrimitives.ReadUInt64LittleEndian(second.Slice(8, 8)));
    }
}
