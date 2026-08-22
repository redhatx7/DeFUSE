using System.Runtime.InteropServices;
using DeFUSE.Interop;
using Microsoft.Extensions.Logging;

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
    private readonly ILogger? _logger;
    private bool _disposed;

    internal FuseMount(FuseSessionHandle session, FuseDeviceHandle device, string mountPoint,
        IReadOnlyList<string> arguments, ILogger? logger)
    {
        _session = session;
        _device = device;
        _logger = logger;
        MountPoint = mountPoint;
        Arguments = arguments;
        Acl = FuseMountOptions.ResolveAcl(arguments);
    }

    /// <summary>The directory the filesystem is mounted on, as an absolute path.</summary>
    public string MountPoint { get; }

    /// <summary>The <c>-o</c> arguments this mount was created with.</summary>
    public IReadOnlyList<string> Arguments { get; }

    /// <summary>
    /// Which callers a session serving this mount will answer, derived from
    /// <see cref="Arguments"/>.
    /// </summary>
    public FuseSessionAcl Acl { get; }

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

        VerifyUnmounted();
    }

    /// <summary>
    /// Confirms the mount actually went away, and detaches it if it did not.
    /// </summary>
    /// <remarks>
    /// <c>fuse_session_unmount</c> returns <c>void</c> and swallows every failure inside
    /// <c>fuse_kern_unmount</c> (<c>lib/mount.c:304-347</c>), so the only way to know whether it
    /// worked is to look. It normally does: that function already detaches lazily —
    /// <c>umount2(MNT_DETACH)</c> unprivileged, <c>fusermount3 --unmount --lazy</c> as a fallback —
    /// so a busy filesystem is not what brings us here. What does is the case libfuse deliberately
    /// declines to handle: a connection that has already errored, where it returns early and leaves
    /// the dead mount in the table.
    /// <para>
    /// The <c>fuse</c> filesystem-type check is what makes unmounting by path defensible at all.
    /// The mount we were asked to remove is gone by definition if the path is unlisted, and if
    /// something unrelated has been mounted there in the meantime, detaching it would be someone
    /// else's outage. Matching the type narrows that to another FUSE filesystem arriving on the
    /// same path within the same teardown, which is as far as a path-based check can go.
    /// </para>
    /// <para>Teardown must not fail <see cref="Dispose"/>, so everything here is logged, not thrown.</para>
    /// </remarks>
    private void VerifyUnmounted()
    {
        try
        {
            if (!IsFuseMountPoint(MountPoint))
            {
                return;
            }

            _logger?.LogWarning(
                "{MountPoint} is still mounted after fuse_session_unmount; detaching it.",
                MountPoint);

            if (LibC.Umount2(MountPoint, LibC.MNT_DETACH) == 0)
            {
                return;
            }

            _logger?.LogError(
                "umount2({MountPoint}, MNT_DETACH) failed with errno {Errno}. " +
                "Clean up with: fusermount3 -u {MountPoint}",
                MountPoint, Marshal.GetLastPInvokeError(), MountPoint);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Could not verify that {MountPoint} was unmounted.", MountPoint);
        }
    }

    /// <summary>True when <paramref name="path"/> is listed as a FUSE mount point.</summary>
    /// <remarks>
    /// Read from <c>/proc/self/mounts</c> rather than probed with <c>stat</c>: a mount whose server
    /// has gone away answers no syscalls at all, so touching the path itself could block forever
    /// during teardown. Fields are space-separated as <c>source target fstype options …</c>, with
    /// spaces in the target escaped as <c>\040</c>.
    /// </remarks>
    private static bool IsFuseMountPoint(string path)
    {
        foreach (var line in File.ReadLines("/proc/self/mounts"))
        {
            if (line.Split(' ') is not [_, var target, var type, ..])
            {
                continue;
            }

            if (target.Replace("\\040", " ") == path &&
                (type == "fuse" || type.StartsWith("fuse.", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }
}
