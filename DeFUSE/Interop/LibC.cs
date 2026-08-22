using System.Runtime.InteropServices;

namespace DeFUSE.Interop;

/// <summary>
/// Kernel <c>struct iovec</c>, for scatter/gather I/O.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct IoVec
{
    public unsafe void* Base;
    public nuint Len;
}

/// <summary>
/// Kernel <c>struct pollfd</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PollFd
{
    public int Fd;
    public short Events;
    public short Revents;
}

/// <summary>
/// Direct bindings to the libc syscall wrappers DeFUSE needs.
/// </summary>
/// <remarks>
/// Widths matter here: <c>read</c> and <c>write</c> return <c>ssize_t</c> and take <c>size_t</c>,
/// both 64-bit on the platforms this library targets. Declaring them as <c>int</c> truncates the
/// return value and passes a half-width count.
/// </remarks>
internal static partial class LibC
{
    private const string Library = "libc";

    /* poll(2) event bits */
    public const short POLLIN = 0x001;
    public const short POLLERR = 0x008;
    public const short POLLHUP = 0x010;
    public const short POLLNVAL = 0x020;

    /* fcntl(2) commands */
    public const int F_DUPFD_CLOEXEC = 1030;

    /* eventfd(2) flags */
    public const int EFD_CLOEXEC = 0x80000;
    public const int EFD_NONBLOCK = 0x800;

    /// <summary>
    /// <c>umount2(2)</c> flag: detach the mount now and clean it up once nothing is using it.
    /// </summary>
    public const int MNT_DETACH = 2;

    [LibraryImport(Library, EntryPoint = "read", SetLastError = true)]
    public static unsafe partial nint Read(int fd, void* buffer, nuint count);

    [LibraryImport(Library, EntryPoint = "write", SetLastError = true)]
    public static unsafe partial nint Write(int fd, void* buffer, nuint count);

    /// <summary>
    /// Gathered write. DeFUSE uses this to emit a reply header and its payload in a single
    /// syscall, which the kernel treats as one atomic FUSE message.
    /// </summary>
    [LibraryImport(Library, EntryPoint = "writev", SetLastError = true)]
    public static unsafe partial nint WriteV(int fd, IoVec* iov, int iovcnt);

    [LibraryImport(Library, EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    /// <summary>
    /// <c>fcntl(2)</c>, declared with a fixed third argument.
    /// </summary>
    /// <remarks>
    /// <c>fcntl</c> is variadic in C. Binding it with a fixed signature is safe on the System V
    /// AMD64 ABI because the integer register save area is populated unconditionally by a variadic
    /// callee's prologue — only the vector save is gated on <c>AL</c> — so <c>va_arg(ap, int)</c>
    /// still reads the third argument out of <c>rdx</c>. Only integer commands may be used here.
    /// </remarks>
    [LibraryImport(Library, EntryPoint = "fcntl", SetLastError = true)]
    public static partial int Fcntl(int fd, int cmd, int arg);

    [LibraryImport(Library, EntryPoint = "poll", SetLastError = true)]
    public static unsafe partial int Poll(PollFd* fds, nuint nfds, int timeout);

    [LibraryImport(Library, EntryPoint = "eventfd", SetLastError = true)]
    public static partial int EventFd(uint initval, int flags);

    /// <summary>
    /// The effective user id of this process, which is the identity a FUSE mount belongs to.
    /// </summary>
    /// <remarks>
    /// Declared without <c>SetLastError</c> deliberately: POSIX specifies that <c>geteuid</c>
    /// always succeeds, so there is no error to read and paying for a <c>errno</c> capture on
    /// every call would be noise.
    /// </remarks>
    [LibraryImport(Library, EntryPoint = "geteuid")]
    public static partial uint GetEUid();

    /// <summary>Unmounts <paramref name="target"/>. Used only as a fallback during teardown.</summary>
    [LibraryImport(Library, EntryPoint = "umount2", StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true)]
    public static partial int Umount2(string target, int flags);
}
