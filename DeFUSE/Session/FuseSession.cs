using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeFUSE.Abi;
using DeFUSE.FileSystem;
using DeFUSE.Interop;
using DeFUSE.Mount;
using Microsoft.Extensions.Logging;

namespace DeFUSE.Session;

/// <summary>
/// Reads FUSE requests from the kernel and drives them into an <see cref="IFuseFileSystem"/>.
/// </summary>
/// <remarks>
/// The loop runs on its own dedicated thread rather than the thread pool, because
/// <c>read(2)</c> on <c>/dev/fuse</c> blocks: parking a pool thread on it for the life of the
/// mount would starve the pool of exactly the thread that async handlers need to resume on.
/// <para>
/// Shutdown goes through <c>poll(2)</c> on the device descriptor and an <c>eventfd</c>. A blocking
/// read cannot be cancelled by a token, and relying on unmount-induced <c>ENODEV</c> to break the
/// loop only works when something else unmounts first. Polling both descriptors makes
/// cancellation deterministic in either direction.
/// </para>
/// </remarks>
public sealed class FuseSession : IDisposable
{
    private readonly FuseMount _mount;
    private readonly IFuseFileSystem _fileSystem;
    private readonly FuseSessionOptions _options;
    private readonly ILogger? _logger;
    private readonly FuseChannel _channel;
    private readonly RequestScopePool _pool;
    private readonly FuseDispatcher _dispatcher;
    private readonly int _wakeupFd;

    /// <summary>How long teardown waits for asynchronous handlers to finish replying.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    private Thread? _reader;
    private volatile bool _stopping;
    private bool _disposed;

    /// <summary>Creates a session over an existing mount.</summary>
    /// <param name="mount">The mount to serve. Its lifetime must outlast this session.</param>
    /// <param name="fileSystem">The filesystem implementation.</param>
    /// <param name="options">Session tunables. Defaults are used when null.</param>
    /// <param name="logger">Optional log sink.</param>
    public FuseSession(FuseMount mount, IFuseFileSystem fileSystem,
        FuseSessionOptions? options = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(fileSystem);

        _mount = mount;
        _fileSystem = fileSystem;
        _options = options ?? new FuseSessionOptions();
        _logger = logger;

        _channel = new FuseChannel(mount.Device);
        _pool = new RequestScopePool(_options.RequestBufferSize, _options.MaxPooledRequests);
        _dispatcher = new FuseDispatcher(fileSystem, _options, _pool, logger);

        _wakeupFd = LibC.EventFd(0, LibC.EFD_CLOEXEC | LibC.EFD_NONBLOCK);
        if (_wakeupFd < 0)
        {
            _channel.Dispose();
            throw new ExternalException("Could not create the shutdown eventfd.",
                Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>The negotiated connection, available once the INIT handshake has completed.</summary>
    public FuseConnectionInfo? Connection => _dispatcher.Connection;

    /// <summary>
    /// Serves requests until the filesystem is unmounted or <paramref name="cancellationToken"/>
    /// fires.
    /// </summary>
    /// <returns>A task that completes when the loop has stopped and its thread has exited.</returns>
    public Task RunAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_reader is not null)
        {
            throw new InvalidOperationException("This session is already running.");
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(Stop);

        _reader = new Thread(() =>
        {
            try
            {
                ReadLoop();
                completion.TrySetResult();
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
            finally
            {
                registration.Dispose();
            }
        })
        {
            Name = $"defuse:{_mount.MountPoint}",
            IsBackground = true,
        };

        _reader.Start();
        return completion.Task;
    }

    /// <summary>
    /// Asks the read loop to stop. Safe to call from any thread, including from a signal handler.
    /// </summary>
    public void Stop()
    {
        if (_stopping)
        {
            return;
        }

        _stopping = true;
        SignalWakeup();
    }

    private unsafe void ReadLoop()
    {
        var descriptors = stackalloc PollFd[2];
        descriptors[0] = new PollFd { Fd = _channel.FileDescriptor, Events = LibC.POLLIN };
        descriptors[1] = new PollFd { Fd = _wakeupFd, Events = LibC.POLLIN };

        _logger?.LogInformation("Serving {MountPoint}.", _mount.MountPoint);

        while (!_stopping && !_dispatcher.Destroyed)
        {
            descriptors[0].Revents = 0;
            descriptors[1].Revents = 0;

            var ready = LibC.Poll(descriptors, 2, timeout: -1);
            if (ready < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno is Errno.EINTR or Errno.EAGAIN)
                {
                    continue;
                }

                throw new IOException($"poll() on the FUSE device failed with errno {errno}.", errno);
            }

            if ((descriptors[1].Revents & LibC.POLLIN) != 0)
            {
                break;
            }

            if ((descriptors[0].Revents & (LibC.POLLERR | LibC.POLLHUP | LibC.POLLNVAL)) != 0)
            {
                _logger?.LogInformation("The FUSE device closed; stopping.");
                break;
            }

            if ((descriptors[0].Revents & LibC.POLLIN) == 0)
            {
                continue;
            }

            if (!ReadAndDispatchOne())
            {
                break;
            }
        }

        _logger?.LogInformation("Stopped serving {MountPoint}.", _mount.MountPoint);
    }

    /// <summary>Reads exactly one request and hands it to the dispatcher.</summary>
    /// <returns>False when the device has closed and the loop should end.</returns>
    private bool ReadAndDispatchOne()
    {
        // Rented before the read because the read needs somewhere to land. On the synchronous path
        // the dispatcher returns it immediately, so steady-state traffic reuses one buffer.
        var scope = _pool.Rent();
        var returnScope = true;

        try
        {
            var status = _channel.Read(scope.Buffer, out var length);

            switch (status)
            {
                case ChannelReadStatus.Closed:
                    return false;

                case ChannelReadStatus.Retry:
                    return true;
            }

            var header = MemoryMarshal.Read<FuseInHeader>(scope.Buffer);

            if (header.Len > (uint)length)
            {
                // One read is one message. A message that claims to be longer than what arrived
                // means the buffer was too small for the kernel's request, which is a sizing bug
                // rather than something to paper over by reading again.
                _logger?.LogError(
                    "Request {Unique} declares {Declared} bytes but only {Read} were read; " +
                    "MaxWrite may be smaller than the kernel's request size.",
                    header.Unique, header.Len, length);
                return true;
            }

            // Ownership passes to the dispatcher, which returns the scope on every path.
            returnScope = false;
            _dispatcher.Dispatch(scope, _channel, header, length);
            return true;
        }
        finally
        {
            if (returnScope)
            {
                _pool.Return(scope);
            }
        }
    }

    private unsafe void SignalWakeup()
    {
        if (_wakeupFd < 0)
        {
            return;
        }

        ulong one = 1;
        _ = LibC.Write(_wakeupFd, &one, sizeof(ulong));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Stop();

        // Stopping the reader is only half of shutdown. A handler that returned an incomplete
        // ValueTask replies from a thread-pool continuation, and that reply writes to the device
        // descriptor — so the descriptor must stay open until those have finished. Joining the
        // reader says nothing about them: it hands ownership of each request away and loops.
        _reader?.Join(TimeSpan.FromSeconds(5));

        // Safe to wait now: with the reader stopped, no new request can start, so "no handlers
        // pending" is a final observation rather than a momentary gap between two requests.
        if (!_dispatcher.WaitForPendingHandlers(DrainTimeout))
        {
            _logger?.LogWarning(
                "Asynchronous handlers were still running after {Seconds}s; their replies will be " +
                "dropped rather than written to a closed descriptor.",
                DrainTimeout.TotalSeconds);
        }

        _channel.Dispose();
        _dispatcher.Dispose();

        if (_wakeupFd >= 0)
        {
            LibC.Close(_wakeupFd);
        }
    }
}
