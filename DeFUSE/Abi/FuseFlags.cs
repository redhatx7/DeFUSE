namespace DeFUSE.Abi;

/// <summary>Bits in <c>fuse_setattr_in.valid</c> selecting which members the kernel actually set.</summary>
[Flags]
public enum FuseSetAttrValid : uint
{
    None = 0,
    Mode = 1 << 0,
    Uid = 1 << 1,
    Gid = 1 << 2,
    Size = 1 << 3,
    ATime = 1 << 4,
    MTime = 1 << 5,
    Fh = 1 << 6,
    ATimeNow = 1 << 7,
    MTimeNow = 1 << 8,
    LockOwner = 1 << 9,
    CTime = 1 << 10,
    KillSuidGid = 1 << 11,
}

/// <summary>Bits the filesystem may set in <c>fuse_open_out.open_flags</c>.</summary>
[Flags]
public enum FuseOpenOutFlags : uint
{
    None = 0,

    /// <summary>Bypass the page cache for this file.</summary>
    DirectIo = 1 << 0,

    /// <summary>Don't invalidate the data cache on open.</summary>
    KeepCache = 1 << 1,

    /// <summary>The file is not seekable.</summary>
    NonSeekable = 1 << 2,

    /// <summary>Allow caching this directory.</summary>
    CacheDir = 1 << 3,

    /// <summary>The file is stream-like (no file position at all).</summary>
    Stream = 1 << 4,

    /// <summary>Don't send FLUSH on close.</summary>
    NoFlush = 1 << 5,

    /// <summary>Allow concurrent direct writes on the same inode.</summary>
    ParallelDirectWrites = 1 << 6,

    /// <summary>The file is backed by a passthrough fd.</summary>
    Passthrough = 1 << 7,
}

/// <summary>Bits the kernel may set in <c>fuse_open_in.open_flags</c> / <c>fuse_create_in.open_flags</c>.</summary>
[Flags]
public enum FuseOpenInFlags : uint
{
    None = 0,

    /// <summary>The filesystem should clear setuid/setgid bits.</summary>
    KillSuidGid = 1 << 0,
}

/// <summary>Bits in <c>fuse_getattr_in.getattr_flags</c>.</summary>
[Flags]
public enum FuseGetAttrFlags : uint
{
    None = 0,

    /// <summary><c>fuse_getattr_in.fh</c> is valid.</summary>
    Fh = 1 << 0,
}

/// <summary>Bits in <c>fuse_notify_inval_entry_out.flags</c>.</summary>
[Flags]
public enum FuseNotifyInvalEntryFlags : uint
{
    None = 0,

    /// <summary>
    /// Expire the entry rather than invalidating it: the kernel drops it from the cache but keeps
    /// the inode, so a subsequent lookup revalidates instead of the entry disappearing outright.
    /// Only honoured when <see cref="FuseInitFlags.HasExpireOnly"/> was negotiated.
    /// </summary>
    ExpireOnly = 1 << 0,
}

/// <summary>Bits in <c>fuse_attr.flags</c>.</summary>
[Flags]
public enum FuseAttrFlags : uint
{
    None = 0,

    /// <summary>Object is a submount root.</summary>
    Submount = 1 << 0,

    /// <summary>Enable DAX for this file in per-inode DAX mode.</summary>
    Dax = 1 << 1,
}

/// <summary>Bits in <c>fuse_release_in.release_flags</c>.</summary>
[Flags]
public enum FuseReleaseFlags : uint
{
    None = 0,
    Flush = 1 << 0,
    FlockUnlock = 1 << 1,
}

/// <summary>Bits in <c>fuse_read_in.read_flags</c>.</summary>
[Flags]
public enum FuseReadFlags : uint
{
    None = 0,

    /// <summary><c>fuse_read_in.lock_owner</c> is valid.</summary>
    LockOwner = 1 << 1,
}

/// <summary>Bits in <c>fuse_write_in.write_flags</c>.</summary>
[Flags]
public enum FuseWriteFlags : uint
{
    None = 0,

    /// <summary>Delayed write from the page cache; the request has no file handle context.</summary>
    Cache = 1 << 0,

    /// <summary><c>fuse_write_in.lock_owner</c> is valid.</summary>
    LockOwner = 1 << 1,

    /// <summary>The filesystem should clear setuid/setgid bits.</summary>
    KillSuidGid = 1 << 2,
}

/// <summary>Bits in <c>fuse_fsync_in.fsync_flags</c>.</summary>
[Flags]
public enum FuseFSyncFlags : uint
{
    None = 0,

    /// <summary>Sync data only, not metadata.</summary>
    FDataSync = 1 << 0,
}

/// <summary>Bits in <c>fuse_lk_in.lk_flags</c>.</summary>
[Flags]
public enum FuseLkFlags : uint
{
    None = 0,
    Flock = 1 << 0,
}

/// <summary>Bits in <c>fuse_ioctl_in.flags</c> and <c>fuse_ioctl_out.flags</c>.</summary>
[Flags]
public enum FuseIoctlFlags : uint
{
    None = 0,

    /// <summary>32-bit compat ioctl on a 64-bit machine.</summary>
    Compat = 1 << 0,

    /// <summary>Not restricted to well-formed ioctls; retry allowed.</summary>
    Unrestricted = 1 << 1,

    /// <summary>Retry with new iovecs.</summary>
    Retry = 1 << 2,

    /// <summary>32-bit ioctl.</summary>
    Is32Bit = 1 << 3,

    /// <summary>Is a directory.</summary>
    Dir = 1 << 4,

    /// <summary>x32 compat ioctl on a 64-bit machine (64-bit time_t).</summary>
    CompatX32 = 1 << 5,
}

/// <summary>Bits in <c>fuse_poll_in.flags</c>.</summary>
[Flags]
public enum FusePollFlags : uint
{
    None = 0,

    /// <summary>Request poll notify.</summary>
    ScheduleNotify = 1 << 0,
}

/// <summary>
/// Directory entry types for <c>fuse_dirent.type</c>. These are the <c>DT_*</c> values from
/// <c>dirent.h</c>, which are the file-type bits of <c>st_mode</c> shifted right by 12.
/// </summary>
public enum FuseFileType : uint
{
    Unknown = 0,
    Fifo = 1,
    CharDevice = 2,
    Directory = 4,
    BlockDevice = 6,
    RegularFile = 8,
    Symlink = 10,
    Socket = 12,
}

/// <summary>
/// The <c>S_IF*</c> file-type bits of <c>st_mode</c>.
/// </summary>
/// <remarks>
/// Named for <c>stat(2)</c>'s field rather than the more obvious "FileMode", which would collide
/// with <see cref="System.IO.FileMode"/> in any file that has the implicit <c>System.IO</c> using
/// — that is, almost every file a consumer writes.
/// </remarks>
public static class StatMode
{
    /// <summary>Mask selecting the file-type bits of a mode.</summary>
    public const uint TypeMask = 0xF000;

    public const uint Fifo = 0x1000;
    public const uint CharDevice = 0x2000;
    public const uint Directory = 0x4000;
    public const uint BlockDevice = 0x6000;
    public const uint RegularFile = 0x8000;
    public const uint Symlink = 0xA000;
    public const uint Socket = 0xC000;

    /// <summary>Derive the <c>DT_*</c> dirent type from a <c>st_mode</c> value.</summary>
    public static FuseFileType ToFileType(uint mode) => (FuseFileType)((mode & TypeMask) >> 12);
}
