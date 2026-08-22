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
/// <para>
/// <b>The INIT handshake happens before the serving loop exists</b>, on a thread of its own that
/// exits once the kernel has been answered. That is what makes a failed
/// <see cref="IFuseFileSystem.Init"/> a failure the caller sees, rather than a mount that has
/// started and answers <see cref="Errno.EIO"/> to everything. Both peer implementations moved the
/// handshake out of their loops for the same reason.
/// </para>
/// </remarks>
public sealed class FuseSession : IDisposable
{
    private readonly string _mountPoint;
    private readonly IFuseFileSystem _fileSystem;
    private readonly FuseSessionOptions _options;
    private readonly ILogger? _logger;
    private readonly FuseChannel _channel;
    private readonly RequestScopePool _pool;
    private readonly FuseDispatcher _dispatcher;
    private readonly int _wakeupFd;

    /// <summary>How long teardown waits for asynchronous handlers to finish replying.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Serialises starting a thread against disposal.
    /// </summary>
    /// <remarks>
    /// The reader is started from a continuation of the handshake, so unlike the handshake thread
    /// it may begin at any moment — including in the middle of <see cref="Dispose"/>. Without this
    /// lock, teardown can read <c>_reader</c> as null, skip joining it, and close the device and
    /// wakeup descriptors while the thread is about to block in <c>poll(2)</c> on them. Closing a
    /// descriptor does not wake a poll that is already waiting on it, so that thread would never
    /// return — and once the descriptor numbers were reissued to the next mount it would start
    /// consuming <i>its</i> requests, leaving that mount hung with no reply to its handshake.
    /// </remarks>
    private readonly object _startGate = new();

    private Thread? _handshakeThread;
    private Thread? _reader;
    private volatile bool _stopping;
    private bool _disposed;

    /// <summary>Creates a session over an existing mount.</summary>
    /// <param name="mount">The mount to serve. Its lifetime must outlast this session.</param>
    /// <param name="fileSystem">The filesystem implementation.</param>
    /// <param name="options">Session tunables. Defaults are used when null.</param>
    /// <param name="logger">Optional log sink.</param>
    /// <remarks>
    /// Which callers are served comes from the mount rather than from
    /// <paramref name="options"/> — see <see cref="FuseMount.Acl"/> — so the option handed to the
    /// kernel and the rule applied to each request cannot disagree.
    /// </remarks>
    public FuseSession(FuseMount mount, IFuseFileSystem fileSystem,
        FuseSessionOptions? options = null, ILogger? logger = null)
        // Arguments evaluate left to right, so the null check runs before anything else is read
        // off the mount.
        : this(Validated(mount).Device, mount.MountPoint, mount.Acl, fileSystem, options, logger)
    {
    }

    /// <summary>
    /// Creates a session over a descriptor directly, for tests that stand in for <c>/dev/fuse</c>
    /// or that need to own the mount as somebody other than this process.
    /// </summary>
    internal FuseSession(FuseDeviceHandle device, string mountPoint, FuseSessionAcl acl,
        IFuseFileSystem fileSystem, FuseSessionOptions? options, ILogger? logger,
        uint? ownerUid = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(fileSystem);

        _mountPoint = mountPoint;
        _fileSystem = fileSystem;
        _options = options ?? new FuseSessionOptions();
        _logger = logger;

        var settings = SessionSettings.Resolve(_options, acl, logger, ownerUid);

        _channel = new FuseChannel(device);
        _pool = new RequestScopePool(settings.RequestBufferSize, _options.MaxPooledRequests);
        _dispatcher = new FuseDispatcher(fileSystem, _options, settings, _pool, logger);

        _wakeupFd = LibC.EventFd(0, LibC.EFD_CLOEXEC | LibC.EFD_NONBLOCK);
        if (_wakeupFd < 0)
        {
            _channel.Dispose();
            throw new ExternalException("Could not create the shutdown eventfd.",
                Marshal.GetLastPInvokeError());
        }
    }

    private static FuseMount Validated(FuseMount mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        return mount;
    }

    /// <summary>The negotiated connection, available once the INIT handshake has completed.</summary>
    public FuseConnectionInfo? Connection => _dispatcher.Connection;

    /// <summary>
    /// Completes with the negotiated connection once the handshake has finished, and faults if it
    /// cannot.
    /// </summary>
    /// <remarks>
    /// Awaiting this is how a caller learns the mount is live without polling
    /// <see cref="Connection"/>. It faults if the filesystem's <see cref="IFuseFileSystem.Init"/>
    /// throws, if the kernel's protocol version cannot be supported, or if the session is stopped
    /// or disposed first — so it never simply hangs.
    /// </remarks>
    public Task<FuseConnectionInfo> Ready => _dispatcher.Initialized;

    /// <summary>
    /// Performs the INIT handshake, without starting to serve requests.
    /// </summary>
    /// <returns>The negotiated connection.</returns>
    /// <remarks>
    /// Optional: <see cref="RunAsync"/> does this itself. It is public for callers that want the
    /// two phases separated — to inspect what was negotiated, or to fail a start-up before
    /// anything is served. Calling it more than once, or calling it and then
    /// <see cref="RunAsync"/>, is safe: the handshake happens once and every caller gets the same
    /// result.
    /// <para>
    /// Requests the kernel sends between the INIT reply and the serving loop starting are not lost;
    /// they wait in the device's queue.
    /// </para>
    /// </remarks>
    public Task<FuseConnectionInfo> HandshakeAsync(CancellationToken cancellationToken = default)
    {
        lock (_startGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_handshakeThread is null)
            {
                _handshakeThread = new Thread(() =>
                {
                    try
                    {
                        HandshakeLoop();
                    }
                    catch (Exception ex)
                    {
                        _dispatcher.TryFaultHandshake(ex);
                    }
                })
                {
                    Name = $"defuse-init:{_mountPoint}",
                    IsBackground = true,
                };

                _handshakeThread.Start();
            }
        }

        // Registered per call and scoped to the handshake *task*, not to the thread that reads
        // INIT. Two things go wrong if it is scoped to the thread. A second caller — RunAsync after
        // an explicit HandshakeAsync — brings its own token, and would find the thread already
        // started and silently drop it. And the thread exits as soon as INIT has been decoded,
        // which is before a slow IFuseFileSystem.Init has returned, so a token cancelled during
        // Init would have nothing left listening.
        if (!cancellationToken.CanBeCanceled)
        {
            return _dispatcher.Initialized;
        }

        var registration = cancellationToken.Register(static state =>
        {
            var session = (FuseSession)state!;
            session.Stop();

            // Stopping alone does not settle a handshake that is waiting on the filesystem rather
            // than on the device: nothing would ever complete it, and the caller would wait for a
            // mount that is already being torn down.
            session._dispatcher.TryFaultHandshake(new OperationCanceledException(
                $"The session was stopped before the INIT handshake completed on {session._mountPoint}."));
        }, this);

        return AwaitHandshake(_dispatcher.Initialized, registration);
    }

    private static async Task<FuseConnectionInfo> AwaitHandshake(
        Task<FuseConnectionInfo> handshake, CancellationTokenRegistration registration)
    {
        try
        {
            return await handshake.ConfigureAwait(false);
        }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Completes the handshake if it has not happened, then serves requests until the filesystem is
    /// unmounted or <paramref name="cancellationToken"/> fires.
    /// </summary>
    /// <returns>A task that completes when the loop has stopped and its thread has exited.</returns>
    /// <remarks>
    /// The returned task faults if the handshake fails, which is the only signal a caller gets that
    /// the mount is unusable. Note that the session does not own the mount: hold the
    /// <see cref="FuseMount"/> in a <c>using</c> so a failure here also unmounts, rather than
    /// leaving a mount point with nothing behind it.
    /// <para>
    /// Argument and state errors — a disposed session, or one already running — surface through the
    /// returned task rather than being thrown synchronously, because this method is asynchronous.
    /// </para>
    /// </remarks>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await HandshakeAsync(cancellationToken).ConfigureAwait(false);

        Task completion;

        lock (_startGate)
        {
            if (_disposed)
            {
                // Torn down while the handshake was completing. The caller cannot have avoided
                // this — the two are concurrent by construction — and the loop it asked for has
                // stopped, which is exactly what this task promises. Faulting would report a
                // clean shutdown as a defect.
                return;
            }

            if (_reader is not null)
            {
                throw new InvalidOperationException("This session is already running.");
            }

            completion = StartReader(cancellationToken);
        }

        await completion.ConfigureAwait(false);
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

    private Task StartReader(CancellationToken cancellationToken)
    {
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
            Name = $"defuse:{_mountPoint}",
            IsBackground = true,
        };

        _reader.Start();
        return completion.Task;
    }

    /// <summary>
    /// Pumps requests until the INIT handshake has been decided, then exits.
    /// </summary>
    /// <remarks>
    /// Normally one message. It can be more: a kernel speaking a newer major version is answered
    /// with a version-only reply and sends a fresh INIT, and anything that arrives before INIT is
    /// refused by the dispatcher's own guard without ending the handshake.
    /// </remarks>
    private void HandshakeLoop()
    {
        _logger?.LogDebug("Waiting for the INIT handshake on {MountPoint}.", _mountPoint);

        while (!_stopping && _dispatcher.HandshakePending)
        {
            if (!WaitReadable() || !ReadAndDispatchOne())
            {
                break;
            }
        }

        if (!_dispatcher.HandshakePending)
        {
            // Decided, one way or the other. An asynchronous Init may still be running; the task
            // the caller is awaiting is what reports its outcome, not this thread.
            return;
        }

        _dispatcher.TryFaultHandshake(_stopping
            ? new OperationCanceledException(
                $"The session was stopped before the INIT handshake completed on {_mountPoint}.")
            : new IOException(
                $"The FUSE device closed before the INIT handshake completed on {_mountPoint}."));
    }

    private void ReadLoop()
    {
        _logger?.LogInformation("Serving {MountPoint}.", _mountPoint);

        while (!_stopping && !_dispatcher.Destroyed)
        {
            if (!WaitReadable() || !ReadAndDispatchOne())
            {
                break;
            }
        }

        _logger?.LogInformation("Stopped serving {MountPoint}.", _mountPoint);
    }

    /// <summary>Blocks until the device has a request waiting.</summary>
    /// <returns>False when the loop should end: shutdown was signalled, or the device closed.</returns>
    private unsafe bool WaitReadable()
    {
        var descriptors = stackalloc PollFd[2];

        while (!_stopping)
        {
            descriptors[0] = new PollFd { Fd = _channel.FileDescriptor, Events = LibC.POLLIN };
            descriptors[1] = new PollFd { Fd = _wakeupFd, Events = LibC.POLLIN };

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
                return false;
            }

            if ((descriptors[0].Revents & (LibC.POLLERR | LibC.POLLHUP | LibC.POLLNVAL)) != 0)
            {
                _logger?.LogInformation("The FUSE device closed; stopping.");
                return false;
            }

            if ((descriptors[0].Revents & LibC.POLLIN) != 0)
            {
                return true;
            }
        }

        return false;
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
        Thread? handshakeThread;
        Thread? reader;

        // Under the same lock the two start paths take, so a thread is either started and
        // therefore visible here, or refused. There is no gap in which one exists unseen.
        lock (_startGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            handshakeThread = _handshakeThread;
            reader = _reader;
        }

        Stop();

        // Stopping the reader is only half of shutdown. A handler that returned an incomplete
        // ValueTask replies from a thread-pool continuation, and that reply writes to the device
        // descriptor — so the descriptor must stay open until those have finished. Joining the
        // reader says nothing about them: it hands ownership of each request away and loops.
        handshakeThread?.Join(TimeSpan.FromSeconds(5));
        reader?.Join(TimeSpan.FromSeconds(5));

        // A caller awaiting Ready is waiting for a handshake that can no longer happen.
        _dispatcher.TryFaultHandshake(new ObjectDisposedException(nameof(FuseSession),
            "The session was disposed before the INIT handshake completed."));

        // Safe to wait now: with the reader stopped, no new request can start, so "no handlers
        // pending" is a final observation rather than a momentary gap between two requests.
        if (!_dispatcher.WaitForPendingHandlers(DrainTimeout))
        {
            _logger?.LogWarning(
                "Asynchronous handlers were still running after {Seconds}s; their replies will be " +
                "dropped rather than written to a closed descriptor.",
                DrainTimeout.TotalSeconds);
        }

        // Here, and not when DESTROY arrived: this is the first point at which no handler is
        // running, which is what lets a filesystem release its state without synchronisation. If
        // the drain above timed out that is no longer true, and the warning it logged is the only
        // signal that the guarantee was not met — telling the filesystem nothing at all would be
        // worse than telling it late.
        _dispatcher.RunFileSystemDestroy(DrainTimeout);

        _channel.Dispose();
        _dispatcher.Dispose();

        // Only once nothing can be holding a scope. Dropping the pooled buffers here keeps a
        // process that mounts and unmounts repeatedly from leaving a pool's worth of Large Object
        // Heap behind on every cycle.
        _pool.Clear();

        if (_wakeupFd >= 0)
        {
            LibC.Close(_wakeupFd);
        }
    }
}
