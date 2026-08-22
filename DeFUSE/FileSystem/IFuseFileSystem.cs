using DeFUSE.Abi;

namespace DeFUSE.FileSystem;

/// <summary>
/// The operations a filesystem may implement.
/// </summary>
/// <remarks>
/// <b>Sync and async in one interface.</b> Every handler returns <see cref="ValueTask"/>, but a
/// synchronous implementation returns <c>default</c>, which allocates nothing and completes
/// inline — the dispatcher detects that and never leaves the reader thread. A handler that needs
/// to await network or disk I/O simply becomes <c>async</c> and the dispatcher detaches it. There
/// is no second interface to implement and no cost for filesystems that never await.
/// <para>
/// <b>Reply exactly once.</b> Each handler is given a reply handle and must call exactly one
/// method on it, either before returning or later from an async continuation. A handler that
/// returns without replying gets an automatic <see cref="Errno.EIO"/> — the request would
/// otherwise hang the calling process forever.
/// </para>
/// <para>
/// <b>Buffer lifetime.</b> Any <see cref="ReadOnlyMemory{T}"/> handed to a handler is a window
/// into a pooled request buffer that stays valid until the returned <see cref="ValueTask"/>
/// completes. An async handler that stores one past that point is reading recycled memory; copy
/// first.
/// </para>
/// <para>
/// Most filesystems should derive from <see cref="FuseFileSystemBase"/>, which supplies an
/// <see cref="Errno.ENOSYS"/> default for every operation, rather than implementing this directly.
/// </para>
/// </remarks>
public interface IFuseFileSystem
{
    /// <summary>
    /// Called once, after the kernel handshake has completed and before any other operation.
    /// </summary>
    /// <param name="connection">
    /// The negotiated connection parameters. Mutable properties on it may be adjusted here.
    /// </param>
    ValueTask Init(FuseConnectionInfo connection);

    /// <summary>Called once when the filesystem is being torn down.</summary>
    /// <remarks>
    /// Runs during session teardown, after every other handler has finished — including
    /// asynchronous ones whose continuations outlive the reader thread. It is therefore the one
    /// place a filesystem may release shared state without synchronising against itself. Note that
    /// this is <i>later</i> than the kernel's DESTROY message, which is acknowledged immediately:
    /// DESTROY means "no further requests are coming", not "the ones already sent have finished".
    /// <para>
    /// Two consequences worth knowing. A session that is never disposed never runs this — the same
    /// is already true of the handler drain. And if that drain times out, teardown continues and
    /// this still runs, but the exclusivity above no longer holds; the session logs a warning when
    /// that happens, and it is the only signal.
    /// </para>
    /// <para>An exception thrown here is logged and swallowed: there is nothing left to abort.</para>
    /// </remarks>
    ValueTask Destroy();

    /// <summary>
    /// Resolves <paramref name="name"/> within the directory identified by
    /// <see cref="FuseCallContext.NodeId"/>.
    /// </summary>
    /// <remarks>
    /// Each successful lookup increments the kernel's reference count on the returned node, which
    /// is later released by <see cref="Forget"/>. A filesystem holding per-inode state must
    /// balance the two.
    /// </remarks>
    ValueTask Lookup(FuseCallContext context, ReadOnlyMemory<byte> name, EntryReply reply);

    /// <summary>
    /// Drops <paramref name="lookupCount"/> references to an inode.
    /// </summary>
    /// <remarks>
    /// FORGET carries no reply — the protocol forbids one — so this is <c>void</c> rather than
    /// returning a <see cref="ValueTask"/>. It must not block.
    /// </remarks>
    void Forget(ulong nodeId, ulong lookupCount);

    /// <summary>Returns the attributes of an inode.</summary>
    ValueTask GetAttr(FuseCallContext context, GetAttrRequest request, AttrReply reply);

    /// <summary>Returns the target of a symbolic link, as raw bytes with no trailing NUL.</summary>
    ValueTask ReadLink(FuseCallContext context, DataReply reply);

    /// <summary>Opens a file and returns a handle for it.</summary>
    ValueTask Open(FuseCallContext context, OpenRequest request, OpenReply reply);

    /// <summary>
    /// Reads from an open file.
    /// </summary>
    /// <remarks>
    /// Returning fewer bytes than requested signals end-of-file, so a short read must be
    /// deliberate rather than a partial-read artefact.
    /// </remarks>
    ValueTask Read(FuseCallContext context, ReadRequest request, DataReply reply);

    /// <summary>
    /// Called on every <c>close(2)</c> of a descriptor, including duplicated ones.
    /// </summary>
    /// <remarks>
    /// This can fire several times per open. Errors returned here surface as the return value of
    /// the caller's <c>close(2)</c>. Release resources in <see cref="Release"/>, not here.
    /// </remarks>
    ValueTask Flush(FuseCallContext context, FlushRequest request, EmptyReply reply);

    /// <summary>
    /// Called once when the last descriptor for an open file is closed.
    /// </summary>
    /// <remarks>The return value is ignored by the kernel; it cannot be surfaced to the caller.</remarks>
    ValueTask Release(FuseCallContext context, ReleaseRequest request, EmptyReply reply);

    /// <summary>Opens a directory and returns a handle for it.</summary>
    ValueTask OpenDir(FuseCallContext context, OpenRequest request, OpenReply reply);

    /// <summary>
    /// Lists directory entries, resuming from <see cref="ReadDirRequest.Offset"/>.
    /// </summary>
    /// <remarks>
    /// The kernel expects "." and ".." to be listed like any other entry. It will call back
    /// repeatedly until a reply comes back with no entries added.
    /// </remarks>
    ValueTask ReadDir(FuseCallContext context, ReadDirRequest request, DirectoryReply reply);

    /// <summary>Called once when a directory handle is closed.</summary>
    ValueTask ReleaseDir(FuseCallContext context, ReleaseRequest request, EmptyReply reply);

    /// <summary>Returns filesystem-wide statistics, as reported by <c>statfs(2)</c> and <c>df</c>.</summary>
    ValueTask StatFs(FuseCallContext context, StatFsReply reply);

    /// <summary>
    /// Checks access permissions.
    /// </summary>
    /// <remarks>
    /// Only called when the filesystem was mounted <i>without</i> <c>default_permissions</c>; with
    /// that option the kernel does the checking and never sends this.
    /// </remarks>
    ValueTask Access(FuseCallContext context, AccessRequest request, EmptyReply reply);

    /// <summary>
    /// Returns one extended attribute's value.
    /// </summary>
    /// <remarks>
    /// When <see cref="GetXAttrRequest.IsSizeProbe"/> is true, answer with
    /// <see cref="XAttrReply.Size"/> instead of data. Reply <see cref="Errno.ENODATA"/> when the
    /// attribute does not exist, and <see cref="Errno.ERANGE"/> when the value is larger than the
    /// offered buffer.
    /// </remarks>
    ValueTask GetXAttr(FuseCallContext context, ReadOnlyMemory<byte> name, GetXAttrRequest request,
        XAttrReply reply);

    /// <summary>Returns all extended attribute names, NUL-separated.</summary>
    ValueTask ListXAttr(FuseCallContext context, GetXAttrRequest request, XAttrReply reply);

    /// <summary>Repositions within a file, for <c>SEEK_DATA</c> and <c>SEEK_HOLE</c>.</summary>
    ValueTask LSeek(FuseCallContext context, LSeekRequest request, LSeekReply reply);
}
