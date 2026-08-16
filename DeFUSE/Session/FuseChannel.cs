using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeFUSE.Abi;
using DeFUSE.Interop;

namespace DeFUSE.Session;

/// <summary>Outcome of a single read from the FUSE device.</summary>
internal enum ChannelReadStatus
{
    /// <summary>A complete request was read.</summary>
    Message,

    /// <summary>A recoverable condition; the caller should read again.</summary>
    Retry,

    /// <summary>The filesystem was unmounted or the connection aborted. Stop reading.</summary>
    Closed,
}

/// <summary>
/// The only type in DeFUSE that performs I/O on the <c>/dev/fuse</c> descriptor.
/// </summary>
/// <remarks>
/// <c>/dev/fuse</c> is message-oriented: one <c>read(2)</c> yields exactly one complete request,
/// and one <c>write(2)</c> delivers exactly one complete reply. That rules out
/// <see cref="FileStream"/>, whose buffering can coalesce or split syscalls and would splice
/// distinct FUSE messages together, and it rules out <see cref="RandomAccess"/>, which issues
/// <c>pread</c> and fails with <c>ESPIPE</c> on a non-seekable character device.
/// <para>
/// Replies need no lock. Each is a single gathered write, which the kernel treats as one atomic
/// message, so several threads may complete requests concurrently.
/// </para>
/// </remarks>
internal sealed class FuseChannel : IDisposable
{
    private readonly FuseDeviceHandle _device;
    private readonly int _fd;
    private bool _refAdded;
    private volatile bool _disposed;

    public FuseChannel(FuseDeviceHandle device)
    {
        _device = device;

        // The reference is held for the channel's whole lifetime rather than taken per syscall:
        // the read loop is the hot path and an interlocked pair per message is pure overhead.
        _device.DangerousAddRef(ref _refAdded);
        if (!_refAdded)
        {
            throw new ObjectDisposedException(nameof(FuseDeviceHandle),
                "The FUSE device descriptor was already closed.");
        }

        _fd = _device.FileDescriptor;
    }

    /// <summary>The raw descriptor, for <c>poll(2)</c>.</summary>
    public int FileDescriptor => _fd;

    /// <summary>
    /// Reads exactly one request into <paramref name="buffer"/>.
    /// </summary>
    public unsafe ChannelReadStatus Read(Span<byte> buffer, out int length)
    {
        length = 0;

        nint read;
        fixed (byte* p = buffer)
        {
            read = LibC.Read(_fd, p, (nuint)buffer.Length);
        }

        if (read >= 0)
        {
            // A read shorter than the header cannot be a request. The kernel does not produce
            // these, but a truncated read must never be reinterpreted as a header.
            if (read < Unsafe.SizeOf<FuseInHeader>())
            {
                return read == 0 ? ChannelReadStatus.Closed : ChannelReadStatus.Retry;
            }

            length = (int)read;
            return ChannelReadStatus.Message;
        }

        return Marshal.GetLastPInvokeError() switch
        {
            // Interrupted, or nothing ready on a non-blocking descriptor.
            Errno.EINTR or Errno.EAGAIN => ChannelReadStatus.Retry,

            // The request was interrupted by the kernel before we managed to read it.
            Errno.ENOENT => ChannelReadStatus.Retry,

            // The filesystem was unmounted, or the connection was aborted via
            // /sys/fs/fuse/connections/*/abort with FUSE_ABORT_ERROR negotiated.
            Errno.ENODEV or Errno.ECONNABORTED => ChannelReadStatus.Closed,

            var errno => throw new IOException(
                $"read() on the FUSE device failed with errno {errno}.", errno),
        };
    }

    /// <summary>
    /// Writes one reply: a <see cref="FuseOutHeader"/> followed by <paramref name="payload"/>.
    /// </summary>
    /// <param name="unique">The <c>unique</c> of the request being answered.</param>
    /// <param name="errno">
    /// A positive errno, or 0 for success. It is negated on the wire, as the protocol requires.
    /// </param>
    /// <param name="payload">
    /// The operation-specific reply body. Must be empty when <paramref name="errno"/> is non-zero:
    /// an error reply is a bare 16-byte header.
    /// </param>
    public unsafe void WriteReply(ulong unique, int errno, ReadOnlySpan<byte> payload)
    {
        // Backstop, not the guarantee. The descriptor number is cached for the channel's lifetime,
        // so writing after disposal would target a number the process no longer owns — and which
        // the kernel may already have reissued to an unrelated file. FuseSession drains
        // asynchronous handlers before disposing, which is what actually makes this unreachable;
        // this check only bounds the damage if that drain times out.
        if (_disposed)
        {
            return;
        }

        var body = errno == 0 ? payload : ReadOnlySpan<byte>.Empty;

        var header = new FuseOutHeader
        {
            Len = (uint)(Unsafe.SizeOf<FuseOutHeader>() + body.Length),
            Error = -errno,
            Unique = unique,
        };

        fixed (byte* bodyPtr = body)
        {
            var vectors = stackalloc IoVec[2];
            vectors[0] = new IoVec { Base = &header, Len = (nuint)Unsafe.SizeOf<FuseOutHeader>() };
            vectors[1] = new IoVec { Base = bodyPtr, Len = (nuint)body.Length };

            var count = body.Length > 0 ? 2 : 1;

            while (true)
            {
                var written = LibC.WriteV(_fd, vectors, count);
                if (written == header.Len)
                {
                    return;
                }

                if (written >= 0)
                {
                    throw new IOException(
                        $"Short write replying to request {unique}: wrote {written} of {header.Len} bytes.");
                }

                switch (Marshal.GetLastPInvokeError())
                {
                    case Errno.EINTR:
                        continue;

                    // ENOENT: the request was already interrupted or aborted, so the kernel has
                    // forgotten it. ENODEV: the filesystem is gone. Both mean the reply is simply
                    // no longer wanted, which is not an error on our side.
                    case Errno.ENOENT:
                    case Errno.ENODEV:
                        return;

                    case var e:
                        throw new IOException(
                            $"write() replying to request {unique} failed with errno {e}.", e);
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_refAdded)
        {
            _device.DangerousRelease();
            _refAdded = false;
        }
    }
}
