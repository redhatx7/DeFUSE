using System.Runtime.InteropServices;
using DeFUSE.Interop;
using Microsoft.Extensions.Logging;

namespace DeFUSE.Mount;

/// <summary>
/// Creates FUSE mounts.
/// </summary>
/// <remarks>
/// libfuse is used for exactly this and nothing else: creating a session, mounting it, and handing
/// back the <c>/dev/fuse</c> descriptor. No <c>fuse_lowlevel_ops</c> table is installed and
/// <c>fuse_session_loop</c> is never called — every protocol message is handled in managed code
/// against the raw kernel ABI.
/// </remarks>
public static class FuseMounter
{
    /// <summary>
    /// The name placed in <c>argv[0]</c>.
    /// </summary>
    /// <remarks>
    /// libfuse parses the vector with <c>fuse_opt_parse</c>, which treats <c>argv[0]</c> as the
    /// program name and begins parsing at <c>argv[1]</c>. Without a placeholder here the first
    /// real argument is silently swallowed and everything after it is misread.
    /// </remarks>
    private const string ProgramName = "defuse";

    /// <summary>Mounts a filesystem at <paramref name="mountPoint"/>.</summary>
    /// <param name="mountPoint">An existing directory to mount on.</param>
    /// <param name="options">Kernel mount options. Defaults to none.</param>
    /// <param name="logger">Optional log sink, used only during teardown.</param>
    /// <exception cref="DirectoryNotFoundException">The mount point does not exist.</exception>
    /// <exception cref="ExternalException">libfuse could not create or mount the session.</exception>
    public static FuseMount Mount(string mountPoint, FuseMountOptions? options = null,
        ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(mountPoint);

        var arguments = (options ?? FuseMountOptions.Default).ToArgumentArray();
        return Mount(mountPoint, arguments, logger);
    }

    /// <summary>
    /// Mounts a filesystem using a pre-rendered argument tail, for options this library does not
    /// model.
    /// </summary>
    /// <param name="mountPoint">An existing directory to mount on.</param>
    /// <param name="arguments">
    /// Arguments <i>after</i> the program name, such as <c>["-o", "allow_other"]</c>. The program
    /// name is prepended internally and must not be included.
    /// </param>
    /// <param name="logger">Optional log sink, used only during teardown.</param>
    /// <remarks>
    /// <see cref="FuseMount.Acl"/> is recovered from <paramref name="arguments"/>, so an
    /// <c>allow_other</c> or <c>allow_root</c> passed this way is enforced exactly as the modelled
    /// option would be.
    /// </remarks>
    public static FuseMount Mount(string mountPoint, string[] arguments, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(mountPoint);
        ArgumentNullException.ThrowIfNull(arguments);

        if (!Directory.Exists(mountPoint))
        {
            throw new DirectoryNotFoundException($"Mount point '{mountPoint}' does not exist.");
        }

        // Canonicalised here, once. The mount table records the absolute path, so teardown's
        // "is it really gone?" check can only match against one; and libfuse resolves the path
        // itself, so passing the relative form would mount one place and verify another.
        mountPoint = Path.GetFullPath(mountPoint);

        var session = CreateSession(arguments);

        try
        {
            var mountResult = LibFuse.SessionMount(session, mountPoint);
            if (mountResult != 0)
            {
                throw new ExternalException(
                    $"fuse_session_mount('{mountPoint}') failed with {mountResult}. " +
                    "Check that /dev/fuse is accessible and fusermount3 is on PATH.",
                    Marshal.GetLastPInvokeError());
            }

            var device = DuplicateDeviceDescriptor(session);
            return new FuseMount(session, device, mountPoint, arguments, logger);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static unsafe FuseSessionHandle CreateSession(string[] arguments)
    {
        using var argv = new NativeArgv(ProgramName, arguments);
        var nativeArgs = argv.ToFuseArgs();

        // Passed by pointer: the C signature takes `struct fuse_args *`. libfuse also rewrites
        // this struct in place with its own parsed copy, which is why the vector's ownership stays
        // with NativeArgv rather than being inferred from the struct afterwards.
        var raw = LibFuse.SessionNew(&nativeArgs, op: nint.Zero, opSize: 0, userData: nint.Zero);

        if (raw == nint.Zero)
        {
            throw new ExternalException(
                "fuse_session_new returned NULL. The argument vector was rejected, or libfuse " +
                "could not allocate the session.", Marshal.GetLastPInvokeError());
        }

        return new FuseSessionHandle(raw);
    }

    /// <summary>
    /// Takes a private, close-on-exec duplicate of the session's device descriptor.
    /// </summary>
    /// <remarks>
    /// The descriptor <c>fuse_session_fd</c> returns is owned by libfuse and closed by
    /// <c>fuse_session_destroy</c>. Duplicating gives DeFUSE a descriptor it can own outright, so
    /// the two lifetimes never collide into a double close. <c>F_DUPFD_CLOEXEC</c> rather than
    /// plain <c>dup</c> keeps the descriptor from leaking into child processes.
    /// </remarks>
    private static FuseDeviceHandle DuplicateDeviceDescriptor(FuseSessionHandle session)
    {
        var sessionFd = LibFuse.SessionFd(session);
        if (sessionFd < 0)
        {
            throw new ExternalException($"fuse_session_fd returned {sessionFd}.");
        }

        var duplicate = LibC.Fcntl(sessionFd, LibC.F_DUPFD_CLOEXEC, 0);
        if (duplicate < 0)
        {
            throw new ExternalException(
                "Could not duplicate the FUSE device descriptor.", Marshal.GetLastPInvokeError());
        }

        return new FuseDeviceHandle(duplicate);
    }
}
