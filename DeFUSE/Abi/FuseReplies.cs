using System.Runtime.InteropServices;

namespace DeFUSE.Abi;

// Kernel reply payloads (`*_out`). Each is written to /dev/fuse immediately after a
// FuseOutHeader. As with the request structs, field order and padding are the ABI.
//
// There is deliberately no FuseDirent struct here: `struct fuse_dirent` ends in a flexible array
// member (`char name[]`), which cannot be expressed as a blittable C# field. Directory entries are
// produced by DeFUSE.FileSystem.DirentWriter instead.

/// <summary>Kernel <c>struct fuse_entry_out</c>. Returned by LOOKUP, MKNOD, MKDIR, SYMLINK, LINK.</summary>
/// <remarks>
/// 128 bytes. A <see cref="NodeId"/> of 0 means "negative entry": the name does not exist, but the
/// kernel may cache that fact for <see cref="EntryValid"/> seconds.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseEntryOut
{
    /// <summary>Inode ID. 0 means a cacheable negative lookup.</summary>
    public ulong NodeId;

    /// <summary>Inode generation. <c>nodeid:generation</c> must be unique for the filesystem's lifetime.</summary>
    public ulong Generation;

    /// <summary>Cache timeout for the name, in seconds.</summary>
    public ulong EntryValid;

    /// <summary>Cache timeout for the attributes, in seconds.</summary>
    public ulong AttrValid;

    public uint EntryValidNsec;
    public uint AttrValidNsec;
    public FuseAttr Attr;
}

/// <summary>Kernel <c>struct fuse_attr_out</c>. Returned by GETATTR and SETATTR.</summary>
/// <remarks>104 bytes.</remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseAttrOut
{
    /// <summary>Cache timeout for the attributes, in seconds.</summary>
    public ulong AttrValid;

    public uint AttrValidNsec;
    public uint Dummy;
    public FuseAttr Attr;
}

/// <summary>Kernel <c>struct fuse_statx_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FuseStatXOut
{
    public ulong AttrValid;
    public uint AttrValidNsec;
    public uint Flags;
    public fixed ulong Spare[2];
    public FuseStatX Stat;
}

/// <summary>Kernel <c>struct fuse_open_out</c>. Returned by OPEN, OPENDIR and CREATE.</summary>
/// <remarks>16 bytes.</remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseOpenOut
{
    /// <summary>Opaque handle chosen by the filesystem; echoed back on every subsequent op.</summary>
    public ulong Fh;

    /// <summary>See <see cref="FuseOpenOutFlags"/>.</summary>
    public uint OpenFlags;

    public int BackingId;
}

/// <summary>
/// The fixed 24-byte prefix of the kernel's <c>struct fuse_dirent</c>.
/// </summary>
/// <remarks>
/// The C struct ends in <c>char name[]</c>, a flexible array member with no blittable C#
/// equivalent, so only the fixed part is modelled. The name and its alignment padding are appended
/// by <c>DeFUSE.FileSystem.DirentWriter</c>.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseDirentHeader
{
    public ulong Ino;

    /// <summary>Offset at which to resume reading <i>after</i> this entry.</summary>
    public ulong Off;

    public uint NameLen;

    /// <summary>A <c>DT_*</c> value; see <see cref="FuseFileType"/>.</summary>
    public uint Type;
}

/// <summary>Kernel <c>struct fuse_copy_file_range_out</c>, the reply to COPY_FILE_RANGE_64.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseCopyFileRangeOut
{
    /// <summary>Bytes copied. 64-bit, unlike <c>fuse_write_out.size</c>.</summary>
    public ulong BytesCopied;
}

/// <summary>Kernel <c>struct fuse_write_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseWriteOut
{
    /// <summary>Number of bytes actually written.</summary>
    public uint Size;

    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_statfs_out</c>.</summary>
/// <remarks>80 bytes.</remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseStatFsOut
{
    public FuseKStatFs St;
}

/// <summary>Kernel <c>struct fuse_getxattr_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseGetXAttrOut
{
    /// <summary>Size the filesystem would need, when the request offered a zero-length buffer.</summary>
    public uint Size;

    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_lk_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseLkOut
{
    public FuseFileLock Lk;
}

/// <summary>Kernel <c>struct fuse_init_out</c>.</summary>
/// <remarks>
/// 64 bytes at protocol 7.45. Older kernels expect a truncated reply — see
/// <see cref="FuseProtocol.CompatInitOutSize"/> and <see cref="FuseProtocol.Compat22InitOutSize"/>.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FuseInitOut
{
    public uint Major;
    public uint Minor;
    public uint MaxReadAhead;

    /// <summary>Low 32 bits of the negotiated capability bitmask.</summary>
    public uint Flags;

    public ushort MaxBackground;
    public ushort CongestionThreshold;

    /// <summary>Largest WRITE payload the filesystem will accept, in bytes.</summary>
    public uint MaxWrite;

    /// <summary>Timestamp granularity in nanoseconds.</summary>
    public uint TimeGran;

    /// <summary>Maximum pages per request; only honoured if FUSE_MAX_PAGES was negotiated.</summary>
    public ushort MaxPages;

    public ushort MapAlignment;

    /// <summary>High 32 bits of the negotiated capability bitmask.</summary>
    public uint Flags2;

    public uint MaxStackDepth;

    /// <summary>Request timeout in seconds; only honoured if FUSE_REQUEST_TIMEOUT was negotiated.</summary>
    public ushort RequestTimeout;

    public fixed ushort Unused[11];
}

/// <summary>Kernel <c>struct fuse_bmap_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseBMapOut
{
    public ulong Block;
}

/// <summary>Kernel <c>struct fuse_ioctl_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseIoctlOut
{
    public int Result;
    public uint Flags;
    public uint InIovs;
    public uint OutIovs;
}

/// <summary>Kernel <c>struct fuse_poll_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FusePollOut
{
    public uint Revents;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_lseek_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseLSeekOut
{
    public ulong Offset;
}

/// <summary>Kernel <c>struct cuse_init_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct CuseInitOut
{
    public uint Major;
    public uint Minor;
    public uint Unused;
    public uint Flags;
    public uint MaxRead;
    public uint MaxWrite;

    /// <summary>Character device major number.</summary>
    public uint DevMajor;

    /// <summary>Character device minor number.</summary>
    public uint DevMinor;

    public fixed uint Spare[10];
}
