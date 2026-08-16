using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DeFUSE.Interop;

/// <summary>
/// Bindings to the small slice of libfuse3 that DeFUSE uses: session creation, mount, unmount,
/// and handing back the <c>/dev/fuse</c> file descriptor. Every protocol message after that is
/// handled in managed code, so none of libfuse's event loop or callback machinery is bound here.
/// </summary>
internal static partial class LibFuse
{
    internal const string Library = "libfuse3";

    /// <summary>
    /// Registers the soname resolver before the first P/Invoke through this class.
    /// </summary>
    /// <remarks>
    /// A static constructor is used rather than a module initializer: the CLR guarantees it runs
    /// before any member of this type is touched, which includes every binding below, and it
    /// avoids taking a dependency on module-initializer ordering in a library.
    /// </remarks>
    static LibFuse() => LibFuseResolver.Register();

    /// <summary>
    /// Creates a FUSE session.
    /// </summary>
    /// <remarks>
    /// The C signature is
    /// <c>struct fuse_session *fuse_session_new(struct fuse_args *args,
    /// const struct fuse_lowlevel_ops *op, size_t op_size, void *userdata)</c>.
    /// <para>
    /// <paramref name="args"/> is a <b>pointer</b>, not a by-value struct, and
    /// <paramref name="opSize"/> is <c>size_t</c>. Passing <c>op = NULL, op_size = 0</c> is what
    /// makes libfuse skip installing an operation table, which is exactly what DeFUSE wants: it
    /// never runs libfuse's session loop.
    /// </para>
    /// <para>
    /// libfuse 3.17 introduced <c>fuse_session_new_versioned</c> and redirects the header macro to
    /// it, but keeps exporting the original <c>fuse_session_new@FUSE_3.0</c> for ABI compatibility.
    /// Binding by name resolves to that stable entry point on every 3.x release.
    /// </para>
    /// </remarks>
    /// <returns>
    /// The raw <c>fuse_session *</c>, or <see cref="nint.Zero"/> on failure. The caller must wrap
    /// this in a <see cref="FuseSessionHandle"/> immediately. <c>LibraryImport</c> cannot marshal a
    /// <see cref="SafeHandle"/> as a <i>return</i> value (only as a parameter), so the wrap has to
    /// happen on the managed side.
    /// </returns>
    [LibraryImport(Library, EntryPoint = "fuse_session_new", SetLastError = true)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe partial nint SessionNew(FuseArgs* args, nint op, nuint opSize, nint userData);

    [LibraryImport(Library, EntryPoint = "fuse_session_mount", StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SessionMount(FuseSessionHandle session, string mountPoint);

    [LibraryImport(Library, EntryPoint = "fuse_session_fd")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int SessionFd(FuseSessionHandle session);

    [LibraryImport(Library, EntryPoint = "fuse_session_unmount")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void SessionUnmount(FuseSessionHandle session);

    // Raw-pointer variants, for use from FuseSessionHandle.ReleaseHandle where the SafeHandle is
    // mid-teardown and cannot be marshalled as itself.

    [LibraryImport(Library, EntryPoint = "fuse_session_unmount")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void SessionUnmountRaw(nint session);

    [LibraryImport(Library, EntryPoint = "fuse_session_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void SessionDestroyRaw(nint session);
}

/// <summary>
/// Resolves the libfuse3 soname at load time.
/// </summary>
/// <remarks>
/// Distributions ship only versioned sonames — <c>libfuse3.so.4</c> on current releases,
/// <c>libfuse3.so.3</c> on older ones — and the unversioned <c>libfuse3.so</c> symlink comes from
/// the <i>devel</i> package, which is usually absent on end-user machines. .NET's native library
/// probing does not append version suffixes, so without this resolver every mount attempt throws
/// <see cref="DllNotFoundException"/> even though libfuse is installed.
/// </remarks>
internal static class LibFuseResolver
{
    private static readonly string[] Candidates =
    [
        "libfuse3.so.4",
        "libfuse3.so.3",
        "libfuse3.so.2",
        "libfuse3.so",
    ];

    /// <summary>
    /// Environment variable that overrides probing with an explicit path, for unusual installs.
    /// </summary>
    public const string PathOverrideVariable = "DEFUSE_LIBFUSE_PATH";

    internal static void Register() =>
        NativeLibrary.SetDllImportResolver(typeof(LibFuseResolver).Assembly, Resolve);

    private static nint Resolve(string libraryName, System.Reflection.Assembly assembly,
        DllImportSearchPath? searchPath)
    {
        if (libraryName != LibFuse.Library)
        {
            return nint.Zero;
        }

        var overridePath = Environment.GetEnvironmentVariable(PathOverrideVariable);
        if (!string.IsNullOrEmpty(overridePath) &&
            NativeLibrary.TryLoad(overridePath, out var overridden))
        {
            return overridden;
        }

        foreach (var candidate in Candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out var handle))
            {
                return handle;
            }
        }

        // Returning zero lets the default resolver run and produce the usual DllNotFoundException,
        // which names the library and is more useful than anything thrown from here.
        return nint.Zero;
    }
}
