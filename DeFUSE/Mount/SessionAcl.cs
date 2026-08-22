namespace DeFUSE.Mount;

/// <summary>
/// Which callers a session will serve, derived from the mount options.
/// </summary>
/// <remarks>
/// The kernel only understands one distinction — the mounting user, or everybody — so anything
/// finer has to be enforced by the filesystem process itself. <c>allow_root</c> is not a kernel
/// option at all: libfuse parses it away, substitutes <c>allow_other</c> so the kernel lets
/// everyone through, and restricts the result inside its own request loop
/// (<c>lib/fuse_lowlevel.c:3171-3181</c>). DeFUSE never runs that loop, so it performs the
/// restriction itself, in <c>FuseDispatcher</c>.
/// <para>
/// This is derived from <see cref="FuseMountOptions"/> rather than configured separately, so the
/// option handed to the kernel and the rule applied to each request cannot disagree.
/// </para>
/// </remarks>
public enum FuseSessionAcl
{
    /// <summary>
    /// Only the user who mounted the filesystem. FUSE's own default, and what you get when
    /// neither <see cref="FuseMountOption.AllowOther"/> nor <see cref="FuseMountOption.AllowRoot"/> is set.
    /// </summary>
    Owner,

    /// <summary>
    /// The mounting user and root. Selected by <see cref="FuseMountOption.AllowRoot"/>.
    /// </summary>
    RootAndOwner,

    /// <summary>
    /// Every user on the machine. Selected by <see cref="FuseMountOption.AllowOther"/>.
    /// </summary>
    All,
}
