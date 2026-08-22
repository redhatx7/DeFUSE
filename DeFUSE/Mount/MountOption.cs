namespace DeFUSE.Mount;

/// <summary>
/// Mount options understood by the FUSE kernel module.
/// </summary>
/// <remarks>
/// Only kernel-ABI options appear here. libfuse's own options — <c>direct_io</c>,
/// <c>kernel_cache</c>, <c>max_read</c> and the like — are deliberately absent: they configure
/// libfuse's request loop, which DeFUSE does not use. Their equivalents are properties on
/// <see cref="DeFUSE.Session.FuseSessionOptions"/> or flags on individual replies.
/// <para>
/// Adding an option means touching three places: this enum, the parameterless set in
/// <see cref="FuseMountOptionsBuilder"/> if it takes no value, and the name mapping in
/// <see cref="FuseMountOptions"/>.
/// </para>
/// </remarks>
public enum FuseMountOption
{
    /* Options that take a value */

    /// <summary>Sets the name of the source in <c>mtab</c>.</summary>
    FsName,

    /// <summary>Sets the filesystem subtype in <c>mtab</c>.</summary>
    SubType,

    /* Parameterless options */

    /// <summary>
    /// Allows all users to access the filesystem. By default access is restricted to the user who
    /// mounted it.
    /// </summary>
    /// <remarks>Selects <see cref="FuseSessionAcl.All"/>, so no caller is filtered out.</remarks>
    AllowOther,

    /// <summary>Allows root to access the filesystem, in addition to the user who mounted it.</summary>
    /// <remarks>
    /// Not a kernel option. libfuse consumes it and substitutes <c>allow_other</c>, which opens the
    /// mount to <i>everyone</i> as far as the kernel is concerned, on the understanding that the
    /// filesystem process will refuse the callers it does not want
    /// (<c>lib/fuse_lowlevel.c:3171-3181</c>). DeFUSE does not run libfuse's request loop, so it
    /// applies that restriction itself: this option selects <see cref="FuseSessionAcl.RootAndOwner"/>,
    /// and every request from another uid is answered <c>EACCES</c> before it reaches the
    /// filesystem.
    /// </remarks>
    AllowRoot,

    /// <summary>
    /// Unmounts automatically when the mounting process exits.
    /// </summary>
    /// <remarks>
    /// Requires <see cref="AllowOther"/> or <see cref="AllowRoot"/>. If neither is set, the system
    /// FUSE configuration must permit <c>allow_other</c> or the mount fails.
    /// </remarks>
    AutoUnmount,

    /// <summary>
    /// Has the kernel perform permission checking from the reported file modes.
    /// </summary>
    /// <remarks>
    /// With this set the kernel stops sending ACCESS requests, since it answers them itself.
    /// </remarks>
    DefaultPermissions,

    /* Flags */

    /// <summary>Enables special character and block devices.</summary>
    Dev,

    /// <summary>Disables special character and block devices.</summary>
    NoDev,

    /// <summary>Honours set-user-id and set-group-id bits on files.</summary>
    Suid,

    /// <summary>Ignores set-user-id and set-group-id bits on files.</summary>
    NoSuid,

    /// <summary>Mounts read-only.</summary>
    Ro,

    /// <summary>Mounts read-write.</summary>
    Rw,

    /// <summary>Allows execution of binaries.</summary>
    Exec,

    /// <summary>Disallows execution of binaries.</summary>
    NoExec,

    /// <summary>Updates inode access times.</summary>
    Atime,

    /// <summary>Does not update inode access times.</summary>
    NoAtime,

    /// <summary>Performs all directory modifications synchronously.</summary>
    DirSync,

    /// <summary>Performs all I/O synchronously.</summary>
    Sync,

    /// <summary>Performs all I/O asynchronously.</summary>
    Async,
}
