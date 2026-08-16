using DeFUSE.Abi;

namespace DeFUSE.FileSystem;

/// <summary>
/// A filesystem that supports nothing, so that a derived class need only override what it does
/// support.
/// </summary>
/// <remarks>
/// Every operation answers <see cref="Errno.ENOSYS"/>, which is the protocol's way of saying "not
/// implemented". For several operations the kernel treats that as permanent and stops sending
/// them at all — so a filesystem that leaves <see cref="Access"/> or <see cref="LSeek"/> alone
/// pays for them exactly once.
/// <para>
/// Every override may be either synchronous (return <c>default</c>) or <c>async</c>; see
/// <see cref="IFuseFileSystem"/> for the contract.
/// </para>
/// </remarks>
public abstract class FuseFileSystemBase : IFuseFileSystem
{
    /// <inheritdoc />
    public virtual ValueTask Init(FuseConnectionInfo connection) => default;

    /// <inheritdoc />
    public virtual ValueTask Destroy() => default;

    /// <inheritdoc />
    public virtual ValueTask Lookup(FuseCallContext context, ReadOnlyMemory<byte> name, EntryReply reply)
    {
        reply.Error(Errno.ENOSYS);
        return default;
    }

    /// <inheritdoc />
    public virtual void Forget(ulong nodeId, ulong lookupCount)
    {
    }

    /// <inheritdoc />
    public virtual ValueTask GetAttr(FuseCallContext context, GetAttrRequest request, AttrReply reply)
    {
        reply.Error(Errno.ENOSYS);
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask ReadLink(FuseCallContext context, DataReply reply)
    {
        reply.Error(Errno.ENOSYS);
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask Open(FuseCallContext context, OpenRequest request, OpenReply reply)
    {
        // Zero-message opens: succeeding with no file handle is the right default, since a
        // filesystem that keeps no per-open state has nothing to allocate here.
        reply.Ok(0);
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask Read(FuseCallContext context, ReadRequest request, DataReply reply)
    {
        reply.Error(Errno.ENOSYS);
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask Flush(FuseCallContext context, FlushRequest request, EmptyReply reply)
    {
        reply.Ok();
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask Release(FuseCallContext context, ReleaseRequest request, EmptyReply reply)
    {
        reply.Ok();
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask OpenDir(FuseCallContext context, OpenRequest request, OpenReply reply)
    {
        reply.Ok(0);
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask ReadDir(FuseCallContext context, ReadDirRequest request, DirectoryReply reply)
    {
        reply.Error(Errno.ENOSYS);
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask ReleaseDir(FuseCallContext context, ReleaseRequest request, EmptyReply reply)
    {
        reply.Ok();
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask StatFs(FuseCallContext context, StatFsReply reply)
    {
        // Answering with zeroed statistics keeps `df` and `statfs(2)` working on filesystems that
        // have no meaningful block accounting. ENOSYS here makes some tools fail outright.
        reply.Ok(new FuseKStatFs { BSize = 4096, FrSize = 4096, NameLen = 255 });
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask Access(FuseCallContext context, AccessRequest request, EmptyReply reply)
    {
        reply.Error(Errno.ENOSYS);
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask GetXAttr(FuseCallContext context, ReadOnlyMemory<byte> name,
        GetXAttrRequest request, XAttrReply reply)
    {
        reply.Error(Errno.ENOSYS);
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask ListXAttr(FuseCallContext context, GetXAttrRequest request, XAttrReply reply)
    {
        reply.Error(Errno.ENOSYS);
        return default;
    }

    /// <inheritdoc />
    public virtual ValueTask LSeek(FuseCallContext context, LSeekRequest request, LSeekReply reply)
    {
        reply.Error(Errno.ENOSYS);
        return default;
    }
}
