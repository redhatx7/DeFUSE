using System.Runtime.InteropServices;
using DeFUSE.Interop;
using DeFUSE.Session;
using Microsoft.Win32.SafeHandles;

namespace DeFUSE.Tests;

/// <summary>
/// A <see cref="FuseChannel"/> wired to a real pipe instead of <c>/dev/fuse</c>.
/// </summary>
/// <remarks>
/// Replies go out through the same <c>writev</c> path the kernel would see, so the bytes captured
/// here are exactly the bytes the kernel would receive — verified without needing a mount, root,
/// or <c>/dev/fuse</c>.
/// </remarks>
internal sealed partial class PipeChannel : IDisposable
{
    private readonly FuseDeviceHandle _writeEnd;
    private readonly SafeFileHandle _readEnd;

    public PipeChannel()
    {
        int readFd, writeFd;

        unsafe
        {
            var fds = stackalloc int[2];
            if (Pipe(fds) != 0)
            {
                throw new IOException(
                    $"pipe() failed with errno {Marshal.GetLastPInvokeError()}.");
            }

            readFd = fds[0];
            writeFd = fds[1];
        }

        // The read end is non-blocking so a test can assert that *nothing* was written — FORGET
        // and BATCH_FORGET must produce no reply at all, and a blocking read would simply hang
        // instead of proving it.
        if (Fcntl(readFd, F_SETFL, O_NONBLOCK) != 0)
        {
            throw new IOException(
                $"fcntl(F_SETFL) failed with errno {Marshal.GetLastPInvokeError()}.");
        }

        _readEnd = new SafeFileHandle(new nint(readFd), ownsHandle: true);
        _writeEnd = new FuseDeviceHandle(writeFd);
        Channel = new FuseChannel(_writeEnd);
    }

    public FuseChannel Channel { get; }

    /// <summary>Reads whatever has been written so far, up to <paramref name="maxBytes"/>.</summary>
    /// <remarks>
    /// A plain <c>read</c>, not <see cref="RandomAccess"/>: a pipe is not seekable, so the
    /// <c>pread</c> that <see cref="RandomAccess"/> issues fails with <c>ESPIPE</c> — the same trap
    /// that rules it out for <c>/dev/fuse</c>.
    /// </remarks>
    public unsafe byte[] ReadWritten(int maxBytes = 4096)
    {
        var buffer = new byte[maxBytes];
        nint read;

        fixed (byte* p = buffer)
        {
            read = ReadFd((int)_readEnd.DangerousGetHandle(), p, (nuint)maxBytes);
        }

        if (read < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is EAGAIN)
            {
                // Nothing was written, which for some operations is the correct behaviour.
                return [];
            }

            throw new IOException($"read() failed with errno {errno}.");
        }

        return buffer[..(int)read];
    }

    public void Dispose()
    {
        Channel.Dispose();
        _writeEnd.Dispose();
        _readEnd.Dispose();
    }

    [LibraryImport("libc", EntryPoint = "pipe", SetLastError = true)]
    private static unsafe partial int Pipe(int* fileDescriptors);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static unsafe partial nint ReadFd(int fd, void* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int Fcntl(int fd, int cmd, int arg);

    private const int F_SETFL = 4;
    private const int O_NONBLOCK = 0x800;
    private const int EAGAIN = 11;
}
