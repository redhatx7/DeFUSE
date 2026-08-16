using System.Runtime.InteropServices;

namespace DeFUSE.Abi;

// Kernel request payloads (`*_in`), in opcode order where practical.
//
// Field order, field width and every Padding/Dummy/Unused/Spare member are the ABI: these structs
// are reinterpreted directly over bytes read from /dev/fuse. Reordering a field, widening a uint,
// or dropping a padding member corrupts every request of that type without failing to compile and
// without throwing.
//
// Variable-length trailing data (names, xattr values, write payloads) is NOT modelled as a field.
// It follows the struct on the wire and is sliced out of the request buffer by the dispatcher.

/// <summary>Kernel <c>struct fuse_forget_in</c>. FORGET carries no reply.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseForgetIn
{
    public ulong NLookup;
}

/// <summary>Kernel <c>struct fuse_forget_one</c>. Repeats <c>count</c> times after BATCH_FORGET.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseForgetOne
{
    public ulong NodeId;
    public ulong NLookup;
}

/// <summary>Kernel <c>struct fuse_batch_forget_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseBatchForgetIn
{
    public uint Count;
    public uint Dummy;
}

/// <summary>Kernel <c>struct fuse_getattr_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseGetAttrIn
{
    /// <summary>See <see cref="FuseGetAttrFlags"/>.</summary>
    public uint GetAttrFlags;

    public uint Dummy;
    public ulong Fh;
}

/// <summary>Kernel <c>struct fuse_statx_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseStatXIn
{
    public uint GetAttrFlags;
    public uint Reserved;
    public ulong Fh;
    public uint SxFlags;
    public uint SxMask;
}

/// <summary>Kernel <c>struct fuse_setattr_in</c>. Valid fields are selected by <see cref="Valid"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseSetAttrIn
{
    /// <summary>Bitmask of <see cref="FuseSetAttrValid"/> flags selecting which members are set.</summary>
    public uint Valid;

    public uint Padding;
    public ulong Fh;
    public ulong Size;
    public ulong LockOwner;
    public ulong ATime;
    public ulong MTime;
    public ulong CTime;
    public uint ATimeNsec;
    public uint MTimeNsec;
    public uint CTimeNsec;
    public uint Mode;
    public uint Unused4;
    public uint Uid;
    public uint Gid;
    public uint Unused5;
}

/// <summary>Kernel <c>struct fuse_mknod_in</c>. Followed by the entry name.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseMkNodIn
{
    public uint Mode;
    public uint Rdev;
    public uint Umask;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_mkdir_in</c>. Followed by the entry name.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseMkDirIn
{
    public uint Mode;
    public uint Umask;
}

/// <summary>Kernel <c>struct fuse_rename_in</c>. Followed by the old name then the new name.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseRenameIn
{
    public ulong NewDir;
}

/// <summary>Kernel <c>struct fuse_rename2_in</c>. Followed by the old name then the new name.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseRename2In
{
    public ulong NewDir;
    public uint Flags;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_link_in</c>. Followed by the new entry name.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseLinkIn
{
    public ulong OldNodeId;
}

/// <summary>Kernel <c>struct fuse_open_in</c>. Used by both OPEN and OPENDIR.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseOpenIn
{
    /// <summary>The <c>open(2)</c> flags (O_RDONLY, O_WRONLY, O_APPEND, ...).</summary>
    public uint Flags;

    /// <summary>See <see cref="FuseOpenInFlags"/>.</summary>
    public uint OpenFlags;
}

/// <summary>Kernel <c>struct fuse_create_in</c>. Followed by the entry name.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseCreateIn
{
    public uint Flags;
    public uint Mode;
    public uint Umask;
    public uint OpenFlags;
}

/// <summary>Kernel <c>struct fuse_release_in</c>. Used by both RELEASE and RELEASEDIR.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseReleaseIn
{
    public ulong Fh;
    public uint Flags;

    /// <summary>See <see cref="FuseReleaseFlags"/>.</summary>
    public uint ReleaseFlags;

    public ulong LockOwner;
}

/// <summary>Kernel <c>struct fuse_flush_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseFlushIn
{
    public ulong Fh;
    public uint Unused;
    public uint Padding;
    public ulong LockOwner;
}

/// <summary>Kernel <c>struct fuse_read_in</c>. Used by READ, READDIR and READDIRPLUS.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseReadIn
{
    public ulong Fh;
    public ulong Offset;

    /// <summary>Maximum number of bytes the reply may carry.</summary>
    public uint Size;

    /// <summary>See <see cref="FuseReadFlags"/>.</summary>
    public uint ReadFlags;

    public ulong LockOwner;
    public uint Flags;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_write_in</c>. Followed by <see cref="Size"/> bytes of data.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseWriteIn
{
    public ulong Fh;
    public ulong Offset;
    public uint Size;

    /// <summary>See <see cref="FuseWriteFlags"/>.</summary>
    public uint WriteFlags;

    public ulong LockOwner;
    public uint Flags;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_fsync_in</c>. Used by FSYNC and FSYNCDIR.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseFSyncIn
{
    public ulong Fh;

    /// <summary>See <see cref="FuseFSyncFlags"/>.</summary>
    public uint FSyncFlags;

    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_setxattr_in</c>. Followed by the name then the value.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseSetXAttrIn
{
    public uint Size;
    public uint Flags;
    public uint SetXAttrFlags;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_getxattr_in</c>. Used by GETXATTR and LISTXATTR.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseGetXAttrIn
{
    /// <summary>Buffer size the caller offers; 0 means "tell me the size you would need".</summary>
    public uint Size;

    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_lk_in</c>. Used by GETLK, SETLK and SETLKW.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseLkIn
{
    public ulong Fh;
    public ulong Owner;
    public FuseFileLock Lk;

    /// <summary>See <see cref="FuseLkFlags"/>.</summary>
    public uint LkFlags;

    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_access_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseAccessIn
{
    public uint Mask;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_init_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FuseInitIn
{
    public uint Major;
    public uint Minor;
    public uint MaxReadAhead;

    /// <summary>Low 32 bits of the capability bitmask. See <see cref="FuseInitFlags"/>.</summary>
    public uint Flags;

    /// <summary>High 32 bits of the capability bitmask; only valid if FUSE_INIT_EXT is set.</summary>
    public uint Flags2;

    public fixed uint Unused[11];
}

/// <summary>Kernel <c>struct fuse_interrupt_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseInterruptIn
{
    /// <summary>The <c>unique</c> of the request being interrupted.</summary>
    public ulong Unique;
}

/// <summary>Kernel <c>struct fuse_bmap_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseBMapIn
{
    public ulong Block;
    public uint BlockSize;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_ioctl_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseIoctlIn
{
    public ulong Fh;

    /// <summary>See <see cref="FuseIoctlFlags"/>.</summary>
    public uint Flags;

    public uint Cmd;
    public ulong Arg;
    public uint InSize;
    public uint OutSize;
}

/// <summary>Kernel <c>struct fuse_ioctl_iovec</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseIoctlIovec
{
    public ulong Base;
    public ulong Len;
}

/// <summary>Kernel <c>struct fuse_poll_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FusePollIn
{
    public ulong Fh;
    public ulong Kh;

    /// <summary>See <see cref="FusePollFlags"/>.</summary>
    public uint Flags;

    public uint Events;
}

/// <summary>Kernel <c>struct fuse_fallocate_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseFAllocateIn
{
    public ulong Fh;
    public ulong Offset;
    public ulong Length;
    public uint Mode;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_lseek_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseLSeekIn
{
    public ulong Fh;
    public ulong Offset;

    /// <summary>SEEK_SET / SEEK_CUR / SEEK_END / SEEK_DATA / SEEK_HOLE.</summary>
    public uint Whence;

    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_copy_file_range_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseCopyFileRangeIn
{
    public ulong FhIn;
    public ulong OffIn;
    public ulong NodeIdOut;
    public ulong FhOut;
    public ulong OffOut;
    public ulong Len;
    public ulong Flags;
}

/// <summary>Kernel <c>struct fuse_setupmapping_in</c> (virtio-fs DAX).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseSetupMappingIn
{
    /// <summary>An already-open handle.</summary>
    public ulong Fh;

    /// <summary>Offset into the file at which the mapping starts.</summary>
    public ulong FOffset;

    /// <summary>Length of the mapping required.</summary>
    public ulong Len;

    public ulong Flags;

    /// <summary>Offset in the memory window.</summary>
    public ulong MOffset;
}

/// <summary>Kernel <c>struct fuse_removemapping_in</c>. Followed by <c>count</c> entries.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseRemoveMappingIn
{
    public uint Count;
}

/// <summary>Kernel <c>struct fuse_removemapping_one</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseRemoveMappingOne
{
    /// <summary>Offset into the DAX window at which to start unmapping.</summary>
    public ulong MOffset;

    public ulong Len;
}

/// <summary>Kernel <c>struct fuse_syncfs_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseSyncFsIn
{
    public ulong Padding;
}

/// <summary>Kernel <c>struct fuse_notify_retrieve_in</c>. Sized to match <c>fuse_write_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseNotifyRetrieveIn
{
    public ulong Dummy1;
    public ulong Offset;
    public uint Size;
    public uint Dummy2;
    public ulong Dummy3;
    public ulong Dummy4;
}

/// <summary>Kernel <c>struct fuse_backing_map</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseBackingMap
{
    public int Fd;
    public uint Flags;
    public ulong Padding;
}

/// <summary>Kernel <c>struct cuse_init_in</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct CuseInitIn
{
    public uint Major;
    public uint Minor;
    public uint Unused;
    public uint Flags;
}
