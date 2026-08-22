namespace DeFUSE.Abi;

/// <summary>
/// Protocol-level constants from the kernel's <c>include/uapi/linux/fuse.h</c>.
/// </summary>
/// <remarks>
/// Ported against FUSE protocol <b>7.45</b>. Every value here is part of the kernel ABI: changing
/// one changes the bytes on the wire.
/// </remarks>
public static class FuseProtocol
{
    /// <summary>Highest protocol major version this library implements.</summary>
    public const uint KernelVersion = 7;

    /// <summary>Highest protocol minor version this library implements.</summary>
    public const uint KernelMinorVersion = 45;

    /// <summary>Lowest protocol minor version this library will negotiate down to.</summary>
    /// <remarks>
    /// 7.12 is the first minor at which every modelled request and reply struct's wire size equals
    /// its <c>sizeof</c>, which is the property this floor exists to buy: below it a decoder would
    /// have to branch on the negotiated minor rather than trust the struct.
    /// <para>
    /// The two boundaries that set it. 7.9 added <c>blksize</c> to <c>fuse_attr</c>, taking
    /// <c>fuse_entry_out</c> from <c>FUSE_COMPAT_ENTRY_OUT_SIZE</c> (120) to 128 and
    /// <c>fuse_attr_out</c> from <c>FUSE_COMPAT_ATTR_OUT_SIZE</c> (96) to 104. 7.12 then added
    /// <c>umask</c> to CREATE, MKNOD and MKDIR, taking <c>fuse_mknod_in</c> from
    /// <c>FUSE_COMPAT_MKNOD_IN_SIZE</c> (8) to 16 and <c>fuse_create_in</c> likewise — and moving
    /// the entry name that follows them from offset 8 to offset 16.
    /// </para>
    /// <para>
    /// INIT itself is exempt and handled separately, because the handshake has to survive meeting a
    /// kernel older than this floor in order to reject it: see <see cref="CompatInitOutSize"/>.
    /// </para>
    /// </remarks>
    public const uint MinimumKernelMinorVersion = 12;

    /// <summary>The inode number of the filesystem root. Always 1.</summary>
    public const ulong RootId = 1;

    /// <summary>Smallest buffer the kernel will accept for a read on <c>/dev/fuse</c>.</summary>
    public const int MinReadBuffer = 8192;

    /// <summary>
    /// Slack added to <c>max_write</c> when sizing a request buffer, so a maximum-size WRITE
    /// payload plus its headers fits in a single read.
    /// </summary>
    public const int BufferHeaderSize = 4096;

    /// <summary>Offset of the trailing <c>name[]</c> within <c>struct fuse_dirent</c>.</summary>
    public const int DirentNameOffset = 24;

    /// <summary>Size of <c>fuse_init_out</c> when negotiating with a pre-7.5 kernel.</summary>
    public const int CompatInitOutSize = 8;

    /// <summary>Size of <c>fuse_init_out</c> when negotiating with a pre-7.23 kernel.</summary>
    public const int Compat22InitOutSize = 24;

    /// <summary>
    /// Capabilities this library has nothing behind, whatever the kernel advertises.
    /// </summary>
    /// <remarks>
    /// The negotiated set is only ever echoed back to the kernel, so a capability that is agreed
    /// but not implemented fails silently rather than loudly. Each of these is refused by
    /// <see cref="DeFUSE.Session.FuseSessionOptions.Capabilities"/> up front instead.
    /// <para>
    /// Membership is derived from one of two reasons, and the comment on each entry says which:
    /// <b>(a)</b> agreeing changes what the kernel sends or stops sending, and nothing here handles
    /// the change — these are the dangerous ones; or <b>(b)</b> agreeing is inert, because the
    /// feature is driven entirely from this side and nothing drives it. Both are refused, because a
    /// capability a caller believes they enabled and which does nothing is a bug report waiting to
    /// happen, but only (a) can corrupt or wedge a mount.
    /// </para>
    /// <para>
    /// Entries leave this set as the matching support lands. Nothing may be added to it that the
    /// default capability set requests — <c>SessionOptionsTests</c> asserts the two are disjoint.
    /// </para>
    /// </remarks>
    public const FuseInitFlags UnsupportedCapabilities =
        /* (a) agreeing changes what the kernel sends */

        // The kernel sends READDIRPLUS instead of READDIR, and there is no handler for it, so every
        // directory read would answer ENOSYS. The likeliest of these to be reached for by mistake:
        // in a list of flags it reads as free performance.
        FuseInitFlags.DoReadDirPlus

        // "Only invalidate cached pages on explicit request" — so the kernel stops invalidating on
        // its own and waits for a FUSE_NOTIFY_INVAL_INODE that this library cannot send, having no
        // notification path at all. The page cache would go stale and stay stale.
        | FuseInitFlags.ExplicitInvalData

        // Changes a request's layout rather than adding to it. Without it the kernel sends
        // FUSE_COMPAT_SETXATTR_IN_SIZE (8) bytes and the name begins at offset 8; with it, 16 bytes
        // and offset 16. FuseSetXAttrIn models only the extended form — correct for the header's
        // sizeof, wrong for the compat wire layout — so agreeing without a decoder that branches on
        // it would read every xattr name out of the wrong place. Remove when SETXATTR decodes both.
        | FuseInitFlags.SetXAttrExt

        // The kernel appends a fuse_secctx_header extension to create, mkdir, symlink and mknod.
        // DeFUSE excludes it from the payload correctly, so names stay intact — but it is dropped
        // rather than surfaced, and the filesystem creates unlabelled files believing it labels them.
        | FuseInitFlags.SecurityCtx

        // Likewise for the fuse_supp_groups extension. Dropping it leaves the filesystem with the
        // caller's fsgid in exactly the case the extension exists to correct.
        | FuseInitFlags.CreateSuppGroup

        // The kernel stops sending the caller's uid and gid, substituting FUSE_INVALID_UIDGID, so
        // SessionAcl could no longer tell the mounting user from anyone else — every request would
        // look foreign. Honouring it would also need an owner argument on the operations that
        // create an inode, since the ids the kernel does send are mapped through the mount rather
        // than the caller's.
        | FuseInitFlags.AllowIdmap

        // The kernel routes requests to io_uring queues this library never creates.
        | FuseInitFlags.OverIoUring

        // The kernel services READ and WRITE directly against a backing descriptor identified by
        // fuse_open_out.backing_id — a value only FUSE_DEV_IOC_BACKING_OPEN can produce, and no
        // ioctl is issued here. Agreeing would let a filesystem set FOPEN_PASSTHROUGH and hand the
        // kernel backing_id 0.
        | FuseInitFlags.Passthrough

        /* (b) agreeing is inert */

        // Marking a submount root needs FUSE_ATTR_SUBMOUNT in FuseAttr.Flags. The bit is reachable
        // on the reply struct, but nothing in this library ever sets it.
        | FuseInitFlags.Submounts

        // Selecting DAX per inode needs FUSE_ATTR_DAX in FuseAttr.Flags, likewise.
        | FuseInitFlags.HasInodeDax

        // Announces that resent requests are handled. There is no notion of them here, and no
        // FUSE_UNIQUE_RESEND check on the way in.
        | FuseInitFlags.HasResend

        // Carried by fuse_init_out.request_timeout, which BuildReply never writes — so it would go
        // out as zero, which is "no timeout requested". Refused rather than tolerated because a
        // caller who set it would reasonably expect a timeout to be in force.
        | FuseInitFlags.RequestTimeout

        // Declares the server's DAX mapping alignment in a fuse_init_out field BuildReply never
        // writes. Only a DAX transport (virtio-fs) offers it, and this library implements neither
        // SETUPMAPPING nor REMOVEMAPPING.
        | FuseInitFlags.MapAlignment

        // The kernel's own header says "reserved, do not use". What a kernel does with it is
        // undefined, which is the whole reason not to send it.
        | FuseInitFlags.InitReserved;

    /// <summary>
    /// Round <paramref name="length"/> up to the kernel's 8-byte record alignment
    /// (<c>FUSE_REC_ALIGN</c>). Directory entries are padded to this boundary; getting it wrong
    /// silently corrupts <c>readdir</c> output.
    /// </summary>
    public static int RecordAlign(int length) => (length + 7) & ~7;

    /// <summary>Total on-wire size of a <c>fuse_dirent</c> carrying a name of the given length.</summary>
    public static int DirentSize(int nameLength) => RecordAlign(DirentNameOffset + nameLength);
}
