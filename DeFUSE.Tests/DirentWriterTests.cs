using System.Buffers.Binary;
using System.Text;
using DeFUSE.Abi;
using DeFUSE.FileSystem;

namespace DeFUSE.Tests;

/// <summary>
/// Byte-exact tests for directory entry encoding.
/// </summary>
/// <remarks>
/// The kernel walks a READDIR reply by stepping <c>FUSE_DIRENT_ALIGN(24 + namelen)</c> bytes at a
/// time. An entry padded to the wrong boundary therefore does not produce one wrong entry — it
/// desynchronises the walk, and every entry after it decodes as garbage. Nothing about that is
/// visible from a passing mount until a directory happens to contain a name of the wrong length,
/// which is why the encoding is asserted byte by byte.
/// </remarks>
public class DirentWriterTests
{
    [Theory]
    [InlineData(1, 32)]   // 24 + 1  -> 25, rounds to 32
    [InlineData(7, 32)]   // 24 + 7  -> 31, rounds to 32
    [InlineData(8, 32)]   // 24 + 8  -> 32, already aligned
    [InlineData(9, 40)]   // 24 + 9  -> 33, rounds to 40
    [InlineData(16, 40)]
    [InlineData(255, 280)] // the longest name Linux permits
    public void EntrySizeRoundsUpToEightBytes(int nameLength, int expected) =>
        Assert.Equal(expected, DirentWriter.EntrySize(nameLength));

    [Fact]
    public void WritesTheExactBytesTheKernelExpects()
    {
        var buffer = new byte[64];
        var name = "hello.txt"u8;

        Assert.True(DirentWriter.TryWrite(buffer, inode: 2, nextOffset: 3,
            FuseFileType.RegularFile, name, out var written));

        // 24 + 9 = 33, aligned up to 40.
        Assert.Equal(40, written);

        Assert.Equal(2ul, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(0, 8)));
        Assert.Equal(3ul, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(8, 8)));
        Assert.Equal(9u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(16, 4)));
        Assert.Equal((uint)FuseFileType.RegularFile,
            BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(20, 4)));

        Assert.Equal("hello.txt", Encoding.UTF8.GetString(buffer.AsSpan(24, 9)));

        // Bytes 33..40 are alignment padding and must be deterministic.
        Assert.All(buffer[33..40].ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void ClearsPaddingLeftBehindByAPreviousEntry()
    {
        // The scratch buffer is pooled, so it arrives holding whatever the last request wrote.
        var buffer = new byte[64];
        Array.Fill(buffer, (byte)0xAB);

        Assert.True(DirentWriter.TryWrite(buffer, 1, 1, FuseFileType.Directory, "a"u8, out var written));

        Assert.Equal(32, written);
        Assert.All(buffer[25..32].ToArray(), b => Assert.Equal(0, b));
    }

    [Fact]
    public void RefusesToWriteWhenTheBufferIsFullAndLeavesItUntouched()
    {
        var buffer = new byte[31]; // one byte short of the 32 an "a" entry needs
        Array.Fill(buffer, (byte)0xCD);

        Assert.False(DirentWriter.TryWrite(buffer, 1, 1, FuseFileType.RegularFile, "a"u8, out var written));

        Assert.Equal(0, written);
        Assert.All(buffer, b => Assert.Equal(0xCD, b));
    }

    [Fact]
    public void EntriesPackBackToBackWithNoGaps()
    {
        var buffer = new byte[256];
        var offset = 0;

        Assert.True(DirentWriter.TryWrite(buffer.AsSpan(offset), 1, 1, FuseFileType.Directory, "."u8,
            out var first));
        offset += first;

        Assert.True(DirentWriter.TryWrite(buffer.AsSpan(offset), 1, 2, FuseFileType.Directory, ".."u8,
            out var second));
        offset += second;

        Assert.True(DirentWriter.TryWrite(buffer.AsSpan(offset), 2, 3, FuseFileType.RegularFile,
            "hello.txt"u8, out var third));

        Assert.Equal(32, first);  // 24 + 1 -> 32
        Assert.Equal(32, second); // 24 + 2 -> 32
        Assert.Equal(40, third);  // 24 + 9 -> 40

        // The second entry begins exactly where the first ended.
        Assert.Equal(1ul, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(32, 8)));
        Assert.Equal(2ul, BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(40, 8)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(48, 4)));
    }

    [Theory]
    [InlineData("with/slash")]
    [InlineData("with\0nul")]
    public void RejectsNamesThatCannotBePathComponents(string name)
    {
        var buffer = new byte[128];
        var bytes = Encoding.UTF8.GetBytes(name);

        Assert.Throws<ArgumentException>(() =>
            DirentWriter.TryWrite(buffer, 1, 1, FuseFileType.RegularFile, bytes, out _));
    }

    [Fact]
    public void RejectsAnEmptyName()
    {
        var buffer = new byte[128];

        Assert.Throws<ArgumentException>(() =>
            DirentWriter.TryWrite(buffer, 1, 1, FuseFileType.RegularFile, ReadOnlySpan<byte>.Empty,
                out _));
    }

    [Fact]
    public void PreservesNamesThatAreNotValidUtf8()
    {
        // Linux filenames are byte strings. A name that cannot round-trip through string must
        // still reach the kernel unchanged, which is why the API takes bytes.
        var buffer = new byte[64];
        byte[] name = [0xFF, 0xFE, 0x80];

        Assert.True(DirentWriter.TryWrite(buffer, 1, 1, FuseFileType.RegularFile, name, out _));
        Assert.Equal(name, buffer[24..27]);
    }
}
