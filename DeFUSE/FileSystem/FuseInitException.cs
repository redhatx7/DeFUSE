using DeFUSE.Abi;

namespace DeFUSE.FileSystem;

/// <summary>
/// Thrown to fail the INIT handshake with a chosen errno.
/// </summary>
/// <remarks>
/// <see cref="IFuseFileSystem.Init"/> has no reply handle, because the handshake is the library's
/// to answer rather than the filesystem's. Throwing is how a filesystem refuses the mount, and any
/// exception will do: the kernel is answered <see cref="Errno.EPROTO"/> and the exception surfaces
/// from the session's start-up. This type exists for the case where the errno itself carries
/// meaning — <see cref="Errno.ENOTSUP"/> for a capability the filesystem needed and did not get,
/// say — so the kernel is told the same thing the caller is.
/// </remarks>
public sealed class FuseInitException : Exception
{
    /// <summary>Fails the handshake with <paramref name="errno"/>.</summary>
    /// <param name="errno">A positive errno, as the reply path expects.</param>
    /// <param name="message">Explanation for the caller. The kernel only ever sees the errno.</param>
    public FuseInitException(int errno, string? message = null)
        : base(message ?? $"The FUSE handshake was refused with errno {errno}.")
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(errno, 0);
        Errno = errno;
    }

    /// <summary>The errno sent to the kernel in place of the INIT reply. Always positive.</summary>
    public int Errno { get; }
}
