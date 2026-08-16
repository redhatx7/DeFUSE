using DeFUSE.Abi;
using DeFUSE.Session;

namespace DeFUSE.FileSystem;

/// <summary>
/// Converts a managed cache lifetime into the seconds/nanoseconds pair the kernel expects.
/// </summary>
internal static class Ttl
{
    public static void Split(TimeSpan ttl, out ulong seconds, out uint nanoseconds)
    {
        if (ttl <= TimeSpan.Zero)
        {
            seconds = 0;
            nanoseconds = 0;
            return;
        }

        var ticks = ttl.Ticks;
        seconds = (ulong)(ticks / TimeSpan.TicksPerSecond);
        nanoseconds = (uint)(ticks % TimeSpan.TicksPerSecond * 100); // one tick is 100 ns
    }
}

// Every reply handle is a readonly struct wrapping a single reference, so it costs nothing to
// pass around and can be captured by an async handler that completes it later. Exactly one method
// must be called on each handle; the scope enforces that.

/// <summary>A reply that carries no payload beyond success or failure.</summary>
public readonly struct EmptyReply
{
    private readonly RequestScope _scope;

    internal EmptyReply(RequestScope scope) => _scope = scope;

    /// <summary>Reports success.</summary>
    public void Ok() => _scope.ReplyEmpty();

    /// <summary>Fails the request with a positive <see cref="Errno"/> value.</summary>
    public void Error(int errno) => _scope.ReplyError(errno);
}

/// <summary>The reply to a LOOKUP, and to the create-style operations that return an entry.</summary>
public readonly struct EntryReply
{
    private readonly RequestScope _scope;

    internal EntryReply(RequestScope scope) => _scope = scope;

    /// <summary>
    /// Reports the entry that was found.
    /// </summary>
    /// <param name="nodeId">
    /// The inode id. Must not be 0 — use <see cref="NotFound"/> for a missing entry.
    /// </param>
    /// <param name="generation">
    /// Distinguishes reuses of the same inode number. The pair
    /// <paramref name="nodeId"/>:<paramref name="generation"/> must be unique for the lifetime of
    /// the filesystem, otherwise a stale NFS handle can resolve to the wrong file.
    /// </param>
    /// <param name="attr">Attributes of the entry.</param>
    /// <param name="entryTimeout">How long the kernel may cache the name-to-inode mapping.</param>
    /// <param name="attrTimeout">How long the kernel may cache <paramref name="attr"/>.</param>
    public void Ok(ulong nodeId, ulong generation, in FuseAttr attr, TimeSpan entryTimeout,
        TimeSpan attrTimeout)
    {
        if (nodeId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeId), "Node id 0 means 'not found'; call NotFound instead.");
        }

        Ttl.Split(entryTimeout, out var entrySeconds, out var entryNsec);
        Ttl.Split(attrTimeout, out var attrSeconds, out var attrNsec);

        var reply = new FuseEntryOut
        {
            NodeId = nodeId,
            Generation = generation,
            EntryValid = entrySeconds,
            EntryValidNsec = entryNsec,
            AttrValid = attrSeconds,
            AttrValidNsec = attrNsec,
            Attr = attr,
        };

        _scope.Reply(reply);
    }

    /// <summary>
    /// Reports that the name does not exist, and lets the kernel cache that fact.
    /// </summary>
    /// <remarks>
    /// This is a <i>successful</i> reply carrying node id 0, not an ENOENT error. It spares the
    /// filesystem a lookup storm for names that are repeatedly probed and repeatedly absent.
    /// Pass <see cref="TimeSpan.Zero"/> to refuse caching, which is equivalent to
    /// <c>Error(Errno.ENOENT)</c> but leaves the choice explicit.
    /// </remarks>
    public void NotFound(TimeSpan entryTimeout)
    {
        Ttl.Split(entryTimeout, out var seconds, out var nsec);
        _scope.Reply(new FuseEntryOut { NodeId = 0, EntryValid = seconds, EntryValidNsec = nsec });
    }

    /// <summary>Fails the request with a positive <see cref="Errno"/> value.</summary>
    public void Error(int errno) => _scope.ReplyError(errno);
}

/// <summary>The reply to a GETATTR or SETATTR.</summary>
public readonly struct AttrReply
{
    private readonly RequestScope _scope;

    internal AttrReply(RequestScope scope) => _scope = scope;

    /// <summary>Reports the attributes, cacheable for <paramref name="timeout"/>.</summary>
    public void Ok(in FuseAttr attr, TimeSpan timeout)
    {
        Ttl.Split(timeout, out var seconds, out var nsec);
        _scope.Reply(new FuseAttrOut { AttrValid = seconds, AttrValidNsec = nsec, Attr = attr });
    }

    /// <summary>Fails the request with a positive <see cref="Errno"/> value.</summary>
    public void Error(int errno) => _scope.ReplyError(errno);
}

/// <summary>The reply to an OPEN or OPENDIR.</summary>
public readonly struct OpenReply
{
    private readonly RequestScope _scope;

    internal OpenReply(RequestScope scope) => _scope = scope;

    /// <summary>
    /// Reports the handle the filesystem chose for this open file.
    /// </summary>
    /// <param name="fileHandle">
    /// An opaque value echoed back on every subsequent operation on this file. Zero is a valid
    /// choice for filesystems that keep no per-open state.
    /// </param>
    /// <param name="flags">Caching and I/O behaviour requested of the kernel.</param>
    public void Ok(ulong fileHandle, FuseOpenOutFlags flags = FuseOpenOutFlags.None) =>
        _scope.Reply(new FuseOpenOut { Fh = fileHandle, OpenFlags = (uint)flags });

    /// <summary>Fails the request with a positive <see cref="Errno"/> value.</summary>
    public void Error(int errno) => _scope.ReplyError(errno);
}

/// <summary>The reply to a READ or READLINK: a raw byte payload.</summary>
public readonly struct DataReply
{
    private readonly RequestScope _scope;

    internal DataReply(RequestScope scope) => _scope = scope;

    /// <summary>
    /// Reports the data read.
    /// </summary>
    /// <remarks>
    /// A reply shorter than the requested size means end-of-file to the kernel, so short reads
    /// must be deliberate. For READLINK the payload is the target path with no trailing NUL.
    /// </remarks>
    public void Ok(ReadOnlySpan<byte> data) => _scope.ReplyBytes(data);

    /// <summary>Fails the request with a positive <see cref="Errno"/> value.</summary>
    public void Error(int errno) => _scope.ReplyError(errno);
}

/// <summary>
/// The reply to a READDIR: a sequence of directory entries built up entry by entry.
/// </summary>
/// <remarks>
/// Add entries with <see cref="TryAdd"/> until it returns false, then call <see cref="Ok"/>. A
/// false return is not an error — it means the kernel's buffer is full, and it will issue another
/// READDIR resuming from the <c>nextOffset</c> of the last entry that <i>did</i> fit. Discard the
/// entry that did not fit and stop; adding further entries after a refusal silently drops them.
/// <para>
/// Calling <see cref="Ok"/> with no entries added is how a filesystem signals end-of-directory.
/// </para>
/// </remarks>
public readonly struct DirectoryReply
{
    private readonly RequestScope _scope;

    internal DirectoryReply(RequestScope scope) => _scope = scope;

    /// <summary>
    /// Appends one entry.
    /// </summary>
    /// <param name="inode">Inode number of the entry.</param>
    /// <param name="nextOffset">
    /// The offset the kernel should resume from after this entry — an opaque cookie, not a byte
    /// offset. A 1-based sequential index is the usual choice.
    /// </param>
    /// <param name="type">The entry's file type.</param>
    /// <param name="name">
    /// The entry name in raw bytes, without a trailing NUL. Filesystem names on Linux are byte
    /// strings, not text, which is why this is not a <see cref="string"/>.
    /// </param>
    /// <returns>False when the reply buffer is full and no more entries fit.</returns>
    public bool TryAdd(ulong inode, ulong nextOffset, FuseFileType type, ReadOnlySpan<byte> name)
    {
        var remaining = _scope.ScratchSpan[_scope.ScratchLength..];
        if (!DirentWriter.TryWrite(remaining, inode, nextOffset, type, name, out var written))
        {
            return false;
        }

        _scope.ScratchLength += written;
        return true;
    }

    /// <summary>Appends one entry whose name is UTF-8 encoded from a <see cref="string"/>.</summary>
    /// <remarks>
    /// A convenience for filesystems whose names really are text. Names that are not valid UTF-8
    /// cannot round-trip through <see cref="string"/> — use the span overload for those.
    /// </remarks>
    public bool TryAdd(ulong inode, ulong nextOffset, FuseFileType type, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        Span<byte> encoded = stackalloc byte[256];
        var maxBytes = System.Text.Encoding.UTF8.GetMaxByteCount(name.Length);
        byte[]? rented = null;
        if (maxBytes > encoded.Length)
        {
            rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes);
            encoded = rented;
        }

        try
        {
            var length = System.Text.Encoding.UTF8.GetBytes(name, encoded);
            return TryAdd(inode, nextOffset, type, encoded[..length]);
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Sends the entries added so far.</summary>
    public void Ok() => _scope.ReplyBytes(_scope.ScratchContent);

    /// <summary>Fails the request with a positive <see cref="Errno"/> value.</summary>
    public void Error(int errno) => _scope.ReplyError(errno);
}

/// <summary>The reply to a STATFS.</summary>
public readonly struct StatFsReply
{
    private readonly RequestScope _scope;

    internal StatFsReply(RequestScope scope) => _scope = scope;

    /// <summary>Reports filesystem-wide statistics.</summary>
    public void Ok(in FuseKStatFs statistics) =>
        _scope.Reply(new FuseStatFsOut { St = statistics });

    /// <summary>Fails the request with a positive <see cref="Errno"/> value.</summary>
    public void Error(int errno) => _scope.ReplyError(errno);
}

/// <summary>The reply to a GETXATTR or LISTXATTR.</summary>
public readonly struct XAttrReply
{
    private readonly RequestScope _scope;

    internal XAttrReply(RequestScope scope) => _scope = scope;

    /// <summary>
    /// Answers a size probe (a request whose <see cref="GetXAttrRequest.Size"/> was zero) by
    /// reporting how large a buffer the caller needs.
    /// </summary>
    public void Size(uint size) => _scope.Reply(new FuseGetXAttrOut { Size = size });

    /// <summary>
    /// Reports the attribute value, or the NUL-separated name list for LISTXATTR.
    /// </summary>
    /// <remarks>
    /// If <paramref name="data"/> is longer than the size the caller offered, reply
    /// <see cref="Errno.ERANGE"/> instead — the kernel does not truncate on the filesystem's behalf.
    /// </remarks>
    public void Ok(ReadOnlySpan<byte> data) => _scope.ReplyBytes(data);

    /// <summary>Fails the request with a positive <see cref="Errno"/> value.</summary>
    public void Error(int errno) => _scope.ReplyError(errno);
}

/// <summary>The reply to an LSEEK.</summary>
public readonly struct LSeekReply
{
    private readonly RequestScope _scope;

    internal LSeekReply(RequestScope scope) => _scope = scope;

    /// <summary>Reports the resulting offset.</summary>
    public void Ok(ulong offset) => _scope.Reply(new FuseLSeekOut { Offset = offset });

    /// <summary>Fails the request with a positive <see cref="Errno"/> value.</summary>
    public void Error(int errno) => _scope.ReplyError(errno);
}
