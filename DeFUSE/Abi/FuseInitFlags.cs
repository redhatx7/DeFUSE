namespace DeFUSE.Abi;

/// <summary>
/// Capability bits negotiated by the INIT handshake.
/// </summary>
/// <remarks>
/// The kernel splits this bitmask across two 32-bit fields on the wire (<c>flags</c> and
/// <c>flags2</c>); this enum joins them into one 64-bit value, so bits 32 and above live in
/// <c>flags2</c>. Bits above 31 are only meaningful when <see cref="InitExt"/> is also set.
/// </remarks>
[Flags]
public enum FuseInitFlags : ulong
{
    None = 0,

    /// <summary>Asynchronous read requests.</summary>
    AsyncRead = 1UL << 0,

    /// <summary>Remote locking for POSIX file locks.</summary>
    PosixLocks = 1UL << 1,

    /// <summary>Kernel sends file handle for fstat, etc. (not yet supported).</summary>
    FileOps = 1UL << 2,

    /// <summary>Handles the O_TRUNC open flag in the filesystem.</summary>
    AtomicOTrunc = 1UL << 3,

    /// <summary>Filesystem handles lookups of "." and "..".</summary>
    ExportSupport = 1UL << 4,

    /// <summary>Filesystem can handle write size larger than 4kB.</summary>
    BigWrites = 1UL << 5,

    /// <summary>Don't apply umask to file mode on create operations.</summary>
    DontMask = 1UL << 6,

    /// <summary>Kernel supports splice write on the device.</summary>
    SpliceWrite = 1UL << 7,

    /// <summary>Kernel supports splice move on the device.</summary>
    SpliceMove = 1UL << 8,

    /// <summary>Kernel supports splice read on the device.</summary>
    SpliceRead = 1UL << 9,

    /// <summary>Remote locking for BSD style file locks.</summary>
    FlockLocks = 1UL << 10,

    /// <summary>Kernel supports ioctl on directories.</summary>
    HasIoctlDir = 1UL << 11,

    /// <summary>Automatically invalidate cached pages.</summary>
    AutoInvalData = 1UL << 12,

    /// <summary>Do READDIRPLUS (READDIR + LOOKUP in one).</summary>
    DoReadDirPlus = 1UL << 13,

    /// <summary>Adaptive readdirplus.</summary>
    ReadDirPlusAuto = 1UL << 14,

    /// <summary>Asynchronous direct I/O submission.</summary>
    AsyncDio = 1UL << 15,

    /// <summary>Use writeback cache for buffered writes.</summary>
    WritebackCache = 1UL << 16,

    /// <summary>Kernel supports zero-message opens.</summary>
    NoOpenSupport = 1UL << 17,

    /// <summary>Allow parallel lookups and readdir.</summary>
    ParallelDirOps = 1UL << 18,

    /// <summary>Filesystem is responsible for clearing setuid and setgid bits.</summary>
    HandleKillPriv = 1UL << 19,

    /// <summary>Filesystem supports POSIX ACLs.</summary>
    PosixAcl = 1UL << 20,

    /// <summary>Reading the device after abort returns ECONNABORTED.</summary>
    AbortError = 1UL << 21,

    /// <summary><c>init_out.max_pages</c> contains the max number of request pages.</summary>
    MaxPages = 1UL << 22,

    /// <summary>Cache READLINK responses.</summary>
    CacheSymlinks = 1UL << 23,

    /// <summary>Kernel supports zero-message opendir.</summary>
    NoOpenDirSupport = 1UL << 24,

    /// <summary>Only invalidate cached pages on explicit request.</summary>
    ExplicitInvalData = 1UL << 25,

    /// <summary><c>init_out.map_alignment</c> contains log2(byte alignment) for foffset and moffset.</summary>
    MapAlignment = 1UL << 26,

    /// <summary>Kernel supports auto-mounting directory submounts.</summary>
    Submounts = 1UL << 27,

    /// <summary>Filesystem is responsible for clearing security.capability and setuid/setgid bits.</summary>
    HandleKillPrivV2 = 1UL << 28,

    /// <summary><c>setxattr_in</c> carries the extra <c>setxattr_flags</c> field.</summary>
    SetXAttrExt = 1UL << 29,

    /// <summary>Extended <c>fuse_init_in</c> request; required for any flag above bit 31.</summary>
    InitExt = 1UL << 30,

    /// <summary>Reserved, do not use.</summary>
    InitReserved = 1UL << 31,

    /* flags2 — the high half. Each requires InitExt. */

    /// <summary>Add security context to create, mkdir, symlink and mknod.</summary>
    SecurityCtx = 1UL << 32,

    /// <summary>Use per-inode DAX.</summary>
    HasInodeDax = 1UL << 33,

    /// <summary>Add supplementary group info to create, mkdir, symlink and mknod.</summary>
    CreateSuppGroup = 1UL << 34,

    /// <summary>Kernel supports expiry-only entry invalidation.</summary>
    HasExpireOnly = 1UL << 35,

    /// <summary>Relax restrictions in FOPEN_DIRECT_IO mode, for example allow shared mmap.</summary>
    DirectIoAllowMmap = 1UL << 36,

    /// <summary>Filesystem supports passthrough of read/write I/O.</summary>
    Passthrough = 1UL << 37,

    /// <summary>Kernel supports explicit export disabling.</summary>
    NoExportSupport = 1UL << 38,

    /// <summary>Filesystem supports resending pending requests.</summary>
    HasResend = 1UL << 39,

    /// <summary>Allow creation of idmapped mounts.</summary>
    AllowIdmap = 1UL << 40,

    /// <summary>Kernel supports the io-uring transport.</summary>
    OverIoUring = 1UL << 41,

    /// <summary><c>init_out.request_timeout</c> contains the timeout, in seconds.</summary>
    RequestTimeout = 1UL << 42,
}

/// <summary>Extension methods for splitting <see cref="FuseInitFlags"/> across the wire fields.</summary>
public static class FuseInitFlagsExtensions
{
    /// <summary>The low 32 bits, which go in <c>fuse_init_out.flags</c>.</summary>
    public static uint Low(this FuseInitFlags flags) => (uint)((ulong)flags & 0xFFFFFFFF);

    /// <summary>The high 32 bits, which go in <c>fuse_init_out.flags2</c>.</summary>
    public static uint High(this FuseInitFlags flags) => (uint)((ulong)flags >> 32);

    /// <summary>Rejoin the two wire fields into a single bitmask.</summary>
    public static FuseInitFlags Combine(uint low, uint high) =>
        (FuseInitFlags)(low | ((ulong)high << 32));
}
