using DeFUSE.Abi;

namespace DeFUSE.FileSystem;

/// <summary>
/// Who is asking, and about what.
/// </summary>
/// <remarks>
/// Passed <b>by value</b>, never by <c>in</c>. An <c>in</c> parameter cannot appear on an
/// <c>async</c> method, so declaring it that way would quietly forbid asynchronous handlers — the
/// one thing the handler contract is built to allow. At 32 bytes the copy is cheaper than the
/// restriction.
/// </remarks>
/// <param name="Unique">Kernel-assigned request id. Useful for correlating log lines.</param>
/// <param name="NodeId">The inode the operation targets.</param>
/// <param name="Uid">Effective user id of the calling process.</param>
/// <param name="Gid">Effective group id of the calling process.</param>
/// <param name="Pid">Process id of the caller. Zero for kernel-initiated requests.</param>
public readonly record struct FuseCallContext(
    ulong Unique,
    ulong NodeId,
    uint Uid,
    uint Gid,
    uint Pid);

/// <summary>Parameters of a GETATTR request.</summary>
/// <param name="FileHandle">
/// The handle from a previous OPEN, valid only when <paramref name="HasFileHandle"/> is true.
/// </param>
/// <param name="HasFileHandle">Whether the kernel supplied a file handle.</param>
public readonly record struct GetAttrRequest(ulong FileHandle, bool HasFileHandle);

/// <summary>Parameters of an OPEN or OPENDIR request.</summary>
/// <param name="Flags">The <c>open(2)</c> flags: O_RDONLY, O_WRONLY, O_APPEND and friends.</param>
/// <param name="KillSuidGid">The filesystem is expected to clear setuid/setgid bits.</param>
public readonly record struct OpenRequest(uint Flags, bool KillSuidGid)
{
    /// <summary>The access-mode bits (<c>O_ACCMODE</c>) of <see cref="Flags"/>.</summary>
    public uint AccessMode => Flags & 3;

    /// <summary>True when the file was opened for reading only.</summary>
    public bool IsReadOnly => AccessMode == 0;
}

/// <summary>Parameters of a READ request.</summary>
/// <param name="FileHandle">The handle returned by OPEN.</param>
/// <param name="Offset">Byte offset to read from.</param>
/// <param name="Size">Maximum number of bytes the reply may carry.</param>
/// <param name="Flags">The <c>open(2)</c> flags the file was opened with.</param>
public readonly record struct ReadRequest(ulong FileHandle, ulong Offset, uint Size, uint Flags);

/// <summary>Parameters of a READDIR request.</summary>
/// <param name="FileHandle">The handle returned by OPENDIR.</param>
/// <param name="Offset">
/// Resume point. Zero on the first call; afterwards it is whatever the filesystem passed as
/// <c>nextOffset</c> to the last entry it successfully added.
/// </param>
/// <param name="Size">Maximum number of bytes the reply may carry.</param>
public readonly record struct ReadDirRequest(ulong FileHandle, ulong Offset, uint Size);

/// <summary>Parameters of a RELEASE or RELEASEDIR request.</summary>
/// <param name="FileHandle">The handle being released.</param>
/// <param name="Flags">The <c>open(2)</c> flags the file was opened with.</param>
/// <param name="ReleaseFlags">Whether a flush or flock unlock is implied.</param>
/// <param name="LockOwner">Lock owner id, valid when <see cref="ReleaseFlags"/> requests a flush.</param>
public readonly record struct ReleaseRequest(
    ulong FileHandle,
    uint Flags,
    FuseReleaseFlags ReleaseFlags,
    ulong LockOwner);

/// <summary>Parameters of a FLUSH request, sent on every <c>close(2)</c> of a file descriptor.</summary>
/// <param name="FileHandle">The handle being flushed.</param>
/// <param name="LockOwner">Lock owner id of the closing descriptor.</param>
public readonly record struct FlushRequest(ulong FileHandle, ulong LockOwner);

/// <summary>Parameters of an ACCESS request.</summary>
/// <param name="Mask">The <c>access(2)</c> mode mask: R_OK, W_OK, X_OK.</param>
public readonly record struct AccessRequest(uint Mask);

/// <summary>Parameters of a GETXATTR or LISTXATTR request.</summary>
/// <param name="Size">
/// Buffer size the caller offers. Zero is a probe: reply with
/// <see cref="XAttrReply.Size"/> rather than data.
/// </param>
public readonly record struct GetXAttrRequest(uint Size)
{
    /// <summary>True when the caller is asking how large a buffer it would need.</summary>
    public bool IsSizeProbe => Size == 0;
}

/// <summary>Parameters of an LSEEK request, used for SEEK_DATA and SEEK_HOLE.</summary>
/// <param name="FileHandle">The handle returned by OPEN.</param>
/// <param name="Offset">The offset to seek from.</param>
/// <param name="Whence">SEEK_DATA (3) or SEEK_HOLE (4).</param>
public readonly record struct LSeekRequest(ulong FileHandle, ulong Offset, uint Whence);
