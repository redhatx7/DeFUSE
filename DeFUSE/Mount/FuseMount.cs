using DeFUSE.Interop;

namespace DeFUSE.Mount;

/// <summary>
/// A live FUSE mount: the libfuse session plus the device descriptor DeFUSE reads and writes.
/// </summary>
/// <remarks>
/// Two resources, two owners, and a required release order. The descriptor is a
/// <c>F_DUPFD_CLOEXEC</c> duplicate of the one libfuse holds, so this type can close its own copy
/// without disturbing libfuse's — and so <c>fuse_session_destroy</c> stays the only thing that
/// closes the original.
/// <para>
/// Disposing closes the descriptor and then unmounts and destroys the session, in that order:
/// destroying a session that is still mounted leaves the mount point wedged until
/// <c>fusermount3 -u</c> is run by hand.
/// </para>
/// </remarks>
public sealed class FuseMount : IDisposable
{
    private readonly FuseSessionHandle _session;
    private readonly FuseDeviceHandle _device;
    private bool _disposed;

    internal FuseMount(FuseSessionHandle session, FuseDeviceHandle device, string mountPoint,
        IReadOnlyList<string> arguments)
    {
        _session = session;
        _device = device;
        MountPoint = mountPoint;
        Arguments = arguments;
    }

    /// <summary>The directory the filesystem is mounted on.</summary>
    public string MountPoint { get; }

    /// <summary>The <c>-o</c> arguments this mount was created with.</summary>
    public IReadOnlyList<string> Arguments { get; }

    /// <summary>True until the mount has been torn down.</summary>
    public bool IsMounted => !_disposed;

    internal FuseDeviceHandle Device => _device;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Our duplicate first; the session's own descriptor belongs to libfuse.
        _device.Dispose();

        // Unmount and destroy are both performed by the handle's release.
        _session.Dispose();
    }
}
