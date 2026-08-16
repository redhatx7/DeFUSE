using System.Runtime.InteropServices;

namespace DeFUSE.Interop;

/// <summary>
/// Owns a libfuse <c>struct fuse_session *</c>.
/// </summary>
/// <remarks>
/// Releasing unmounts and then destroys, in that order — <c>fuse_session_destroy</c> on a session
/// that is still mounted leaves the mount point wedged until <c>fusermount3 -u</c> runs.
/// </remarks>
internal sealed class FuseSessionHandle : SafeHandle
{
    /// <summary>
    /// Takes ownership of a raw <c>fuse_session *</c> returned by <c>fuse_session_new</c>.
    /// </summary>
    public FuseSessionHandle(nint session) : base(nint.Zero, ownsHandle: true) => SetHandle(session);

    public override bool IsInvalid => handle == nint.Zero;

    protected override bool ReleaseHandle()
    {
        LibFuse.SessionUnmountRaw(handle);
        LibFuse.SessionDestroyRaw(handle);
        return true;
    }
}

/// <summary>
/// Owns a file descriptor.
/// </summary>
/// <remarks>
/// DeFUSE only ever wraps its own <c>F_DUPFD_CLOEXEC</c> duplicate of the session descriptor in
/// one of these. The descriptor returned by <c>fuse_session_fd</c> belongs to libfuse and is
/// closed by <c>fuse_session_destroy</c>; wrapping that one as owned would close it twice.
/// </remarks>
internal sealed class FuseDeviceHandle : SafeHandle
{
    public FuseDeviceHandle(int fileDescriptor) : base(new nint(-1), ownsHandle: true) =>
        SetHandle(new nint(fileDescriptor));

    public override bool IsInvalid => handle == new nint(-1) || handle == nint.Zero;

    /// <summary>The raw descriptor. Only valid inside a <c>DangerousAddRef</c>/<c>Release</c> pair.</summary>
    public int FileDescriptor => (int)handle;

    protected override bool ReleaseHandle() => LibC.Close((int)handle) == 0;
}
