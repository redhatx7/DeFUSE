using System.Runtime.InteropServices;
using DeFUSE.Abi;

namespace DeFUSE.FileSystem;

/// <summary>
/// Encodes directory entries in the kernel's <c>struct fuse_dirent</c> wire format.
/// </summary>
/// <remarks>
/// An entry is a 24-byte header — <c>ino</c>, <c>off</c>, <c>namelen</c>, <c>type</c> — followed by
/// the raw name bytes and then zero padding out to an 8-byte boundary. The kernel walks the reply
/// by stepping <c>FUSE_DIRENT_ALIGN(24 + namelen)</c> bytes at a time, so an entry that is padded
/// wrong does not produce a visibly broken entry: it desynchronises the walk and every subsequent
/// entry in the buffer decodes as garbage. That is why this lives in its own type with byte-exact
/// tests rather than being inlined into the reply handle.
/// <para>
/// There is no <c>fuse_dirent</c> struct in the ABI layer to marshal here — the C definition ends
/// in a flexible array member, which has no blittable C# equivalent.
/// </para>
/// </remarks>
public static class DirentWriter
{
    /// <summary>Total on-wire size of an entry with a name of <paramref name="nameLength"/> bytes.</summary>
    public static int EntrySize(int nameLength) => FuseProtocol.DirentSize(nameLength);

    /// <summary>
    /// Writes one directory entry at the start of <paramref name="destination"/>.
    /// </summary>
    /// <param name="destination">Where to write. May be larger than needed.</param>
    /// <param name="inode">Inode number reported for the entry.</param>
    /// <param name="nextOffset">
    /// The offset the kernel should ask for to resume <i>after</i> this entry. It is an opaque
    /// cookie: a sequential index works, and so does a hash, as long as the filesystem can resume
    /// from it. It is not a byte offset into the reply.
    /// </param>
    /// <param name="type">The entry's file type.</param>
    /// <param name="name">The entry name, in raw bytes, with no trailing NUL.</param>
    /// <param name="written">Bytes consumed, including padding. Zero when the write did not fit.</param>
    /// <returns>False when <paramref name="destination"/> is too small; the buffer is untouched.</returns>
    public static bool TryWrite(
        Span<byte> destination,
        ulong inode,
        ulong nextOffset,
        FuseFileType type,
        ReadOnlySpan<byte> name,
        out int written)
    {
        written = 0;

        if (name.IsEmpty)
        {
            throw new ArgumentException("A directory entry name cannot be empty.", nameof(name));
        }

        if (name.IndexOf((byte)0) >= 0 || name.IndexOf((byte)'/') >= 0)
        {
            throw new ArgumentException(
                "A directory entry name cannot contain a NUL or a '/'.", nameof(name));
        }

        var size = EntrySize(name.Length);
        if (destination.Length < size)
        {
            return false;
        }

        var entry = destination[..size];

        // Written as a struct, not with BinaryPrimitives: the FUSE wire format is native-endian
        // (the kernel reads these fields as a C struct), so forcing little-endian here would
        // corrupt every entry on a big-endian host.
        var header = new FuseDirentHeader
        {
            Ino = inode,
            Off = nextOffset,
            NameLen = (uint)name.Length,
            Type = (uint)type,
        };

        MemoryMarshal.Write(entry, in header);
        name.CopyTo(entry[FuseProtocol.DirentNameOffset..]);

        // The alignment padding is part of the record and must be deterministic, not whatever the
        // pooled buffer happened to contain from a previous request.
        entry[(FuseProtocol.DirentNameOffset + name.Length)..].Clear();

        written = size;
        return true;
    }
}
