using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeFUSE.Abi;
using DeFUSE.Interop;

namespace DeFUSE.Tests;

/// <summary>
/// A stand-in for <c>/dev/fuse</c> that a whole <c>FuseSession</c> can be driven over.
/// </summary>
/// <remarks>
/// <see cref="PipeChannel"/> proves what the reply bytes are, but it only carries traffic one way,
/// so nothing above the dispatcher can be tested with it — and the handshake, which is where a
/// failing <c>Init</c> has to be caught, lives in the session. A <c>SOCK_SEQPACKET</c> socket pair
/// is the closest thing to the real device available without one: it is bidirectional, it is
/// pollable, and it preserves message boundaries, so one write is one request and one
/// <c>writev</c> is one reply exactly as the kernel would see them.
/// <para>
/// The session gets <see cref="SessionEnd"/>; the test keeps the other end and plays the kernel.
/// </para>
/// </remarks>
internal sealed partial class FakeFuseDevice : IDisposable
{
    private int _kernelEnd;
    private bool _disposed;

    public FakeFuseDevice()
    {
        int sessionFd;

        unsafe
        {
            var fds = stackalloc int[2];
            if (SocketPair(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0, fds) != 0)
            {
                throw new IOException(
                    $"socketpair() failed with errno {Marshal.GetLastPInvokeError()}.");
            }

            _kernelEnd = fds[0];
            sessionFd = fds[1];
        }

        SessionEnd = new FuseDeviceHandle(sessionFd);
    }

    /// <summary>The descriptor to hand to the session under test.</summary>
    public FuseDeviceHandle SessionEnd { get; }

    /// <summary>The <c>unique</c> the next <see cref="SendRequest"/> will use.</summary>
    public ulong NextUnique { get; private set; } = 1;

    /// <summary>Frames and sends one request, exactly as the kernel would.</summary>
    /// <returns>The <c>unique</c> it was sent with.</returns>
    public unsafe ulong SendRequest(FuseOpCode opCode, ulong nodeId, ReadOnlySpan<byte> payload,
        uint uid = DispatcherHarness.DefaultUid)
    {
        var headerSize = Unsafe.SizeOf<FuseInHeader>();
        var message = new byte[headerSize + payload.Length];

        var header = new FuseInHeader
        {
            Len = (uint)message.Length,
            OpCode = (uint)opCode,
            Unique = NextUnique++,
            NodeId = nodeId,
            Uid = uid,
            Gid = 1000,
            Pid = 4242,
        };

        MemoryMarshal.Write(message, in header);
        payload.CopyTo(message.AsSpan(headerSize));

        fixed (byte* p = message)
        {
            if (WriteFd(_kernelEnd, p, (nuint)message.Length) != message.Length)
            {
                throw new IOException(
                    $"write() to the fake device failed with errno {Marshal.GetLastPInvokeError()}.");
            }
        }

        return header.Unique;
    }

    /// <summary>Sends an INIT request offering <paramref name="kernelFlags"/>.</summary>
    public ulong SendInit(uint major = FuseProtocol.KernelVersion,
        uint minor = FuseProtocol.KernelMinorVersion,
        FuseInitFlags kernelFlags = FuseInitFlags.MaxPages | FuseInitFlags.AsyncRead)
    {
        var request = new FuseInitIn
        {
            Major = major,
            Minor = minor,
            MaxReadAhead = 128 * 1024,
            Flags = kernelFlags.Low(),
            Flags2 = kernelFlags.High(),
        };

        return SendRequest(FuseOpCode.Init, nodeId: 0, DispatcherHarness.Serialize(request));
    }

    /// <summary>Waits for one reply and returns its bytes, or an empty array on timeout.</summary>
    /// <remarks>
    /// Bounded rather than blocking: a test whose expectation is wrong should fail with an
    /// assertion, not hang the suite. The wait is a real <c>poll(2)</c>, so a reply that does
    /// arrive is picked up immediately however long the timeout allows.
    /// </remarks>
    public unsafe byte[] ReadReply(TimeSpan? timeout = null)
    {
        var descriptor = new PollFd { Fd = _kernelEnd, Events = LibC.POLLIN };
        var milliseconds = (int)(timeout ?? TimeSpan.FromSeconds(10)).TotalMilliseconds;

        if (LibC.Poll(&descriptor, 1, milliseconds) <= 0)
        {
            return [];
        }

        var buffer = new byte[8192];
        nint read;

        fixed (byte* p = buffer)
        {
            read = ReadFd(_kernelEnd, p, (nuint)buffer.Length);
        }

        if (read < 0)
        {
            throw new IOException($"read() failed with errno {Marshal.GetLastPInvokeError()}.");
        }

        return buffer[..(int)read];
    }

    /// <summary>Closes the kernel's end, which the session sees as the device going away.</summary>
    public void Disconnect()
    {
        if (_kernelEnd < 0)
        {
            return;
        }

        LibC.Close(_kernelEnd);
        _kernelEnd = -1;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Disconnect();
        SessionEnd.Dispose();
    }

    private const int AF_UNIX = 1;
    private const int SOCK_SEQPACKET = 5;
    private const int SOCK_CLOEXEC = 0x80000;

    [LibraryImport("libc", EntryPoint = "socketpair", SetLastError = true)]
    private static unsafe partial int SocketPair(int domain, int type, int protocol,
        int* fileDescriptors);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static unsafe partial nint ReadFd(int fd, void* buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static unsafe partial nint WriteFd(int fd, void* buffer, nuint count);
}
