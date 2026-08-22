using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeFUSE.Abi;
using DeFUSE.FileSystem;
using DeFUSE.Mount;
using Microsoft.Extensions.Logging;

namespace DeFUSE.Session;

/// <summary>
/// Routes one decoded request to the filesystem and makes sure the request is answered and its
/// buffer returned exactly once.
/// </summary>
/// <remarks>
/// The sync/async split lives here. A handler that completes synchronously — which is every
/// handler that returns <c>default</c> — never leaves the reader thread and its buffer goes
/// straight back to the pool. A handler that returns an incomplete <see cref="ValueTask"/> hands
/// ownership of the buffer to a continuation, and the reader thread carries on immediately.
/// </remarks>
internal sealed class FuseDispatcher : IDisposable
{
    private readonly IFuseFileSystem _fileSystem;
    private readonly FuseSessionOptions _options;
    private readonly SessionSettings _settings;
    private readonly RequestScopePool _pool;
    private readonly ILogger? _logger;

    private volatile bool _initialized;

    /// <summary>Completed with the negotiated connection once INIT has been answered.</summary>
    /// <remarks>
    /// The handshake is the one exchange whose outcome the <i>caller</i> needs, not the kernel:
    /// a filesystem whose <see cref="IFuseFileSystem.Init"/> fails must fail the mount rather than
    /// leave a session that answers EIO to everything. Continuations run asynchronously so an
    /// awaiting caller never resumes on the thread that is still pumping the handshake.
    /// </remarks>
    private readonly TaskCompletionSource<FuseConnectionInfo> _handshake =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Handlers that returned an incomplete <see cref="ValueTask"/> and have not finished.</summary>
    /// <remarks>
    /// These outlive the reader thread: their continuations resume on the thread pool and reply
    /// from there. Teardown has to wait for them, because the reply path writes to the device
    /// descriptor and stopping the reader says nothing about whether they are done.
    /// </remarks>
    private int _pending;

    private readonly ManualResetEventSlim _drained = new(initialState: true);

    /// <summary>
    /// Guards <see cref="_pending"/> together with the signal derived from it.
    /// </summary>
    /// <remarks>
    /// Interlocked alone is not enough: the counter and the event have to move as one. Without
    /// this lock, a handler that decrements 1→0 and is preempted before signalling can be overtaken
    /// by the reader dispatching the next request (0→1, reset), after which the preempted thread
    /// signals anyway — leaving the event set while a handler is still running, so teardown would
    /// close the descriptor underneath it. The lock is uncontended in practice and never touches
    /// the synchronous fast path, which does not register at all.
    /// </remarks>
    private readonly object _pendingGate = new();

    private bool _drainedDisposed;

    public FuseDispatcher(IFuseFileSystem fileSystem, FuseSessionOptions options,
        SessionSettings settings, RequestScopePool pool, ILogger? logger)
    {
        _fileSystem = fileSystem;
        _options = options;
        _settings = settings;
        _pool = pool;
        _logger = logger;
    }

    /// <summary>The negotiated connection, available once INIT has completed.</summary>
    public FuseConnectionInfo? Connection { get; private set; }

    /// <summary>Completes with the negotiated connection, or faults if the handshake fails.</summary>
    public Task<FuseConnectionInfo> Initialized => _handshake.Task;

    /// <summary>
    /// True until an INIT has been decided one way or the other, so the handshake reader knows
    /// whether to keep pumping.
    /// </summary>
    /// <remarks>
    /// Cleared before <see cref="IFuseFileSystem.Init"/> is awaited, not after. An asynchronous
    /// <c>Init</c> hands its continuation to the thread pool, and the handshake reader must stop
    /// at that point rather than loop round and consume the requests that follow — those belong to
    /// the serving loop. <see cref="Initialized"/>, not this flag, is what says the handshake
    /// finished.
    /// </remarks>
    public volatile bool HandshakePending = true;

    /// <summary>Set when the kernel sends DESTROY; the read loop stops afterwards.</summary>
    public volatile bool Destroyed;

    /// <summary>Latch making <see cref="RunFileSystemDestroy"/> a once-only call.</summary>
    private int _destroyed;

    /// <summary>
    /// Fails the handshake from outside, for a session that gave up waiting for INIT.
    /// </summary>
    /// <returns>False if the handshake had already been decided.</returns>
    public bool TryFaultHandshake(Exception exception)
    {
        HandshakePending = false;
        return _handshake.TrySetException(exception);
    }

    /// <summary>
    /// Dispatches the request currently held in <paramref name="scope"/>.
    /// </summary>
    /// <remarks>Always returns the scope to the pool, on every path including exceptions.</remarks>
    public void Dispatch(RequestScope scope, FuseChannel channel, in FuseInHeader header, int length)
    {
        var opCode = (FuseOpCode)header.OpCode;

        // The three operations the protocol forbids answering. Telling the scope up front means
        // every reply path below becomes a no-op for them, rather than each one having to remember.
        //
        // FORGET and BATCH_FORGET must not be answered because the kernel has already retired that
        // `unique`, so a reply could be matched against an unrelated request. NOTIFY_REPLY is worse
        // and for the opposite reason: its `unique` was never the kernel's to issue. It is the
        // notify-unique *this side* chose when it sent the RETRIEVE being answered, drawn from a
        // private counter with no relation to the kernel's request numbering — so replying pushes a
        // foreign number into the kernel's completion lookup.
        var needsReply = opCode is not (
            FuseOpCode.Forget or FuseOpCode.BatchForget or FuseOpCode.NotifyReply);
        scope.Initialize(channel, header.Unique, needsReply);

        try
        {
            var payload = SlicePayload(scope, header, length);
            var context = new FuseCallContext(header.Unique, header.NodeId, header.Uid, header.Gid,
                header.Pid);

            if (!_initialized && opCode != FuseOpCode.Init)
            {
                // The kernel does not normally send anything before INIT completes; if it happens,
                // failing loudly beats dispatching into a filesystem that has not been started.
                _logger?.LogWarning("Received {OpCode} before the INIT handshake completed.", opCode);
                scope.ReplyError(Errno.EIO);
                Finish(scope);
                return;
            }

            if (IsRefusedByAcl(opCode, header.Uid))
            {
                _logger?.LogDebug(
                    "Refusing {OpCode} from uid {Uid}: this mount serves {Acl}.",
                    opCode, header.Uid, _settings.Acl);
                scope.ReplyError(Errno.EACCES);
                Finish(scope);
                return;
            }

            Route(scope, opCode, context, payload);
        }
        catch (Exception ex)
        {
            Fail(scope, opCode, ex);
            Finish(scope);
        }
    }

    /// <summary>
    /// Whether the session's ACL forbids <paramref name="opCode"/> from <paramref name="uid"/>.
    /// </summary>
    /// <remarks>
    /// This is the enforcement half of <c>allow_root</c>. The kernel only knows "owner" and
    /// "everyone", so <see cref="FuseSessionAcl.RootAndOwner"/> is a mount the kernel has been told is
    /// open to everyone, narrowed back down here — the restriction libfuse would apply in the
    /// request loop DeFUSE does not run (<c>lib/fuse_lowlevel.c:2819-2828</c>).
    /// <para>
    /// The exempt opcodes are the ones the kernel issues on its own behalf, without a caller behind
    /// them, so their uid field carries nothing worth deciding on. Refusing them would break the
    /// mount for the owner too, and FORGET worst of all: it takes no reply, so an EACCES for it is
    /// not even delivered — the inode simply keeps its kernel reference count for the life of the
    /// mount. Nothing here weakens the check, because none of these names an inode the caller has
    /// not already been allowed to look up.
    /// </para>
    /// </remarks>
    private bool IsRefusedByAcl(FuseOpCode opCode, uint uid)
    {
        var denied = _settings.Acl switch
        {
            FuseSessionAcl.Owner => uid != _settings.OwnerUid,
            FuseSessionAcl.RootAndOwner => uid != _settings.OwnerUid && uid != 0,
            _ => false,
        };

        return denied && opCode is not (
            FuseOpCode.Init or
            FuseOpCode.Destroy or
            FuseOpCode.Read or
            FuseOpCode.Write or
            FuseOpCode.FSync or
            FuseOpCode.Release or
            FuseOpCode.ReadDir or
            FuseOpCode.ReadDirPlus or
            FuseOpCode.FSyncDir or
            FuseOpCode.ReleaseDir or
            FuseOpCode.NotifyReply or
            FuseOpCode.Forget or
            FuseOpCode.BatchForget);
    }

    private void Route(RequestScope scope, FuseOpCode opCode, FuseCallContext context,
        ReadOnlyMemory<byte> payload)
    {
        switch (opCode)
        {
            case FuseOpCode.Init:
                // Decoded here rather than inside the handler: an async method cannot take a
                // ref struct parameter, so the span has to be consumed before the await boundary.
                Complete(HandleInit(scope, DecodeTolerant<FuseInitIn>(payload.Span)), scope);
                return;

            case FuseOpCode.Destroy:
                // Acknowledged here, but the filesystem is not told here. DESTROY means "no further
                // requests are coming", not "everything already in flight has finished" — earlier
                // asynchronous handlers are still running on the pool at this point, and calling
                // IFuseFileSystem.Destroy now would race them. It is called from teardown instead,
                // once the drain has completed. Both peers separate the two the same way.
                Destroyed = true;
                scope.ReplyEmpty();
                Finish(scope);
                return;

            case FuseOpCode.Forget:
            {
                // Returns immediately on failure, like every other TryDecode call site: the helper
                // has already finished the scope, and falling through to a second Finish would
                // return the same buffer to the pool twice — after which two concurrent requests
                // would be handed the same one.
                if (!TryDecode<FuseForgetIn>(scope, payload.Span, out var forget))
                {
                    return;
                }

                _fileSystem.Forget(context.NodeId, forget.NLookup);
                Finish(scope);
                return;
            }

            case FuseOpCode.BatchForget:
                HandleBatchForget(payload.Span);
                Finish(scope);
                return;

            case FuseOpCode.NotifyReply:
                // Routed explicitly, even though there is nothing to do with it yet: falling to the
                // default arm would log it as an unhandled opcode, which it is not — it is an
                // answer to a RETRIEVE this library does not yet send. The scope already knows not
                // to reply.
                Finish(scope);
                return;

            case FuseOpCode.Interrupt:
                // Answering ENOSYS tells the kernel this filesystem cannot act on interrupts; it
                // records that and stops sending them, so this costs one reply per mount.
                scope.ReplyError(Errno.ENOSYS);
                Finish(scope);
                return;

            case FuseOpCode.Lookup:
            {
                if (!TryReadName(scope, payload, 0, out var name))
                {
                    return;
                }

                Complete(_fileSystem.Lookup(context, name, new EntryReply(scope)), scope);
                return;
            }

            case FuseOpCode.GetAttr:
            {
                if (!TryDecode<FuseGetAttrIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                var hasFh = ((FuseGetAttrFlags)input.GetAttrFlags & FuseGetAttrFlags.Fh) != 0;
                var request = new GetAttrRequest(input.Fh, hasFh);
                Complete(_fileSystem.GetAttr(context, request, new AttrReply(scope)), scope);
                return;
            }

            case FuseOpCode.ReadLink:
                Complete(_fileSystem.ReadLink(context, new DataReply(scope)), scope);
                return;

            case FuseOpCode.Open:
            case FuseOpCode.OpenDir:
            {
                if (!TryDecode<FuseOpenIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                var killSuidGid =
                    ((FuseOpenInFlags)input.OpenFlags & FuseOpenInFlags.KillSuidGid) != 0;
                var request = new OpenRequest(input.Flags, killSuidGid);
                var reply = new OpenReply(scope);

                Complete(opCode == FuseOpCode.Open
                    ? _fileSystem.Open(context, request, reply)
                    : _fileSystem.OpenDir(context, request, reply), scope);
                return;
            }

            case FuseOpCode.Read:
            {
                if (!TryDecode<FuseReadIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                var request = new ReadRequest(input.Fh, input.Offset, input.Size, input.Flags);
                Complete(_fileSystem.Read(context, request, new DataReply(scope)), scope);
                return;
            }

            case FuseOpCode.ReadDir:
            {
                if (!TryDecode<FuseReadIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                // The entry buffer has to exist before the filesystem starts adding to it, and it
                // is bounded by what the kernel said it can accept.
                var size = Math.Min(input.Size, (uint)_settings.RequestBufferSize);
                scope.RentScratch((int)size);

                var request = new ReadDirRequest(input.Fh, input.Offset, size);
                Complete(_fileSystem.ReadDir(context, request, new DirectoryReply(scope)), scope);
                return;
            }

            case FuseOpCode.Release:
            case FuseOpCode.ReleaseDir:
            {
                if (!TryDecode<FuseReleaseIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                var request = new ReleaseRequest(input.Fh, input.Flags,
                    (FuseReleaseFlags)input.ReleaseFlags, input.LockOwner);
                var reply = new EmptyReply(scope);

                Complete(opCode == FuseOpCode.Release
                    ? _fileSystem.Release(context, request, reply)
                    : _fileSystem.ReleaseDir(context, request, reply), scope);
                return;
            }

            case FuseOpCode.Flush:
            {
                if (!TryDecode<FuseFlushIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                var request = new FlushRequest(input.Fh, input.LockOwner);
                Complete(_fileSystem.Flush(context, request, new EmptyReply(scope)), scope);
                return;
            }

            case FuseOpCode.StatFs:
                Complete(_fileSystem.StatFs(context, new StatFsReply(scope)), scope);
                return;

            case FuseOpCode.Access:
            {
                if (!TryDecode<FuseAccessIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                Complete(
                    _fileSystem.Access(context, new AccessRequest(input.Mask), new EmptyReply(scope)),
                    scope);
                return;
            }

            case FuseOpCode.GetXAttr:
            {
                if (!TryDecode<FuseGetXAttrIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                if (!TryReadName(scope, payload, Unsafe.SizeOf<FuseGetXAttrIn>(), out var name))
                {
                    return;
                }

                var request = new GetXAttrRequest(input.Size);
                Complete(_fileSystem.GetXAttr(context, name, request, new XAttrReply(scope)), scope);
                return;
            }

            case FuseOpCode.ListXAttr:
            {
                if (!TryDecode<FuseGetXAttrIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                Complete(
                    _fileSystem.ListXAttr(context, new GetXAttrRequest(input.Size),
                        new XAttrReply(scope)), scope);
                return;
            }

            case FuseOpCode.LSeek:
            {
                if (!TryDecode<FuseLSeekIn>(scope, payload.Span, out var input))
                {
                    return;
                }

                var request = new LSeekRequest(input.Fh, input.Offset, input.Whence);
                Complete(_fileSystem.LSeek(context, request, new LSeekReply(scope)), scope);
                return;
            }

            default:
                // ENOSYS is the protocol's "not implemented", and for many operations the kernel
                // records it and stops asking. Anything not routed above lands here, including
                // every write-path opcode.
                _logger?.LogDebug("Unhandled opcode {OpCode}; replying ENOSYS.", opCode);
                scope.ReplyError(Errno.ENOSYS);
                Finish(scope);
                return;
        }
    }

    /// <summary>
    /// Guarantees that the handshake task is settled however this method leaves.
    /// </summary>
    /// <remarks>
    /// The inner method already answers the failures it expects. This exists for the ones it does
    /// not: the reply write failing because the device went away while an asynchronous
    /// <see cref="IFuseFileSystem.Init"/> was running, or a logger sink throwing from the line that
    /// records the negotiated connection. Both happen <i>after</i> <see cref="HandshakePending"/>
    /// has been cleared, so the handshake reader has already exited and nothing else is left to
    /// notice — a caller awaiting <c>Ready</c> would wait forever for a mount that has already
    /// failed. The exception continues to the ordinary failure path afterwards.
    /// </remarks>
    private async ValueTask HandleInit(RequestScope scope, FuseInitIn request)
    {
        try
        {
            await NegotiateInit(scope, request).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TryFaultHandshake(ex);
            throw;
        }
    }

    private async ValueTask NegotiateInit(RequestScope scope, FuseInitIn request)
    {
        if (_initialized)
        {
            // The kernel sends exactly one INIT per connection. A second would re-enter
            // IFuseFileSystem.Init on a filesystem that is already serving, so it is refused
            // rather than obeyed.
            _logger?.LogError("Received a second INIT after the handshake completed.");
            scope.ReplyError(Errno.EIO);
            return;
        }

        var outcome = FuseInitNegotiator.Negotiate(request, _options, _settings.MaxWrite,
            out var versionReply, out var replySize, out var connection);

        switch (outcome)
        {
            case InitOutcome.Unsupported:
                _logger?.LogError(
                    "Kernel FUSE protocol {Major}.{Minor} is not supported by this library.",
                    request.Major, request.Minor);
                scope.ReplyError(Errno.EPROTO);
                TryFaultHandshake(new FuseInitException(Errno.EPROTO,
                    $"Kernel FUSE protocol {request.Major}.{request.Minor} is not supported by " +
                    "this library."));
                return;

            case InitOutcome.VersionDowngrade:
                // The only outcome that leaves HandshakePending set: the kernel lowers itself to
                // our major version and sends a fresh INIT, which the same reader must pick up.
                _logger?.LogInformation(
                    "Kernel offered FUSE {Major}.{Minor}; advertising {OurMajor}.{OurMinor} and awaiting its retry.",
                    request.Major, request.Minor, FuseProtocol.KernelVersion,
                    FuseProtocol.KernelMinorVersion);
                scope.ReplyTruncated(versionReply, replySize);
                return;

            case InitOutcome.Established:
            default:
                // Cleared before the await, so an asynchronous Init does not leave the handshake
                // reader pumping requests that belong to the serving loop.
                HandshakePending = false;

                try
                {
                    await _fileSystem.Init(connection!).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Not routed through Fail: an EIO reply would leave the kernel believing the
                    // handshake succeeded, and every request afterwards would meet the pre-INIT
                    // guard instead of a failure the caller can see. _initialized stays false and
                    // the exception reaches whoever called RunAsync.
                    var errno = ex is FuseInitException init ? init.Errno : Errno.EPROTO;
                    _logger?.LogError(ex,
                        "The filesystem's Init failed; answering the handshake with errno {Errno}.",
                        errno);
                    scope.ReplyError(errno);
                    TryFaultHandshake(ex);
                    return;
                }

                var reply = FuseInitNegotiator.BuildReply(connection!);
                Connection = connection;

                // Marked established before the reply goes out: once the kernel has it, requests
                // can arrive immediately.
                _initialized = true;

                _logger?.LogInformation(
                    "FUSE {Major}.{Minor} established; max_write={MaxWrite}, capabilities={Capabilities}.",
                    reply.Major, reply.Minor, reply.MaxWrite, connection!.EnabledCapabilities);

                scope.ReplyTruncated(reply, replySize);
                _handshake.TrySetResult(connection!);
                return;
        }
    }

    /// <summary>
    /// Tells the filesystem it is being torn down, exactly once.
    /// </summary>
    /// <param name="timeout">How long to wait for an asynchronous <c>Destroy</c> to finish.</param>
    /// <remarks>
    /// Called from teardown rather than from the DESTROY message, so that no handler is still
    /// running when the filesystem releases its state. That is the whole point of the split, and it
    /// is what both peers do: fuser calls <c>Filesystem::destroy</c> only after joining every
    /// session thread — its signature takes <c>&amp;mut self</c> where every other operation takes
    /// <c>&amp;self</c>, so concurrent access is not expressible — and go-fuse documents
    /// <c>OnUnmount</c> as running "after processing the last request".
    /// <para>
    /// Skipped when the handshake never completed. <see cref="IFuseFileSystem.Init"/> and
    /// <see cref="IFuseFileSystem.Destroy"/> are a pair; calling the second on a filesystem that was
    /// never given the first would be surprising.
    /// </para>
    /// </remarks>
    public void RunFileSystemDestroy(TimeSpan timeout)
    {
        if (Interlocked.Exchange(ref _destroyed, 1) != 0 || Connection is null)
        {
            return;
        }

        try
        {
            var pending = _fileSystem.Destroy();

            // Almost always synchronous — the base implementation returns default — in which case
            // this neither blocks nor allocates a Task. A ValueTask may only be consumed once, so
            // the two paths are kept apart rather than awaiting after AsTask().
            if (pending.IsCompleted)
            {
                pending.GetAwaiter().GetResult();
                return;
            }

            if (!pending.AsTask().Wait(timeout))
            {
                _logger?.LogWarning(
                    "The filesystem's Destroy did not finish within {Seconds}s; teardown is " +
                    "continuing without it.", timeout.TotalSeconds);
            }
        }
        catch (Exception ex)
        {
            // Teardown must not fail: there is nothing left to abort, and the caller is already
            // on their way out.
            _logger?.LogError(ex, "The filesystem's Destroy threw.");
        }
    }

    private void HandleBatchForget(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < Unsafe.SizeOf<FuseBatchForgetIn>())
        {
            return;
        }

        var batch = MemoryMarshal.Read<FuseBatchForgetIn>(payload);
        var entries = payload[Unsafe.SizeOf<FuseBatchForgetIn>()..];
        var stride = Unsafe.SizeOf<FuseForgetOne>();

        // The count is taken from the wire, so it is bounded by what actually arrived rather than
        // trusted: a malformed count must not walk off the end of the buffer.
        var available = entries.Length / stride;
        var count = Math.Min((int)batch.Count, available);

        for (var i = 0; i < count; i++)
        {
            var one = MemoryMarshal.Read<FuseForgetOne>(entries[(i * stride)..]);
            _fileSystem.Forget(one.NodeId, one.NLookup);
        }
    }

    /// <summary>
    /// Isolates the operation payload from the request buffer.
    /// </summary>
    /// <remarks>
    /// Requests may carry trailing extensions (security contexts, supplementary groups) whose
    /// length lives in <see cref="FuseInHeader.TotalExtLen"/>, counted in 8-byte units. Those bytes
    /// sit after the operation's own payload and must be excluded, or a name would pick up the
    /// extension block as part of itself.
    /// </remarks>
    private static ReadOnlyMemory<byte> SlicePayload(RequestScope scope, in FuseInHeader header,
        int length)
    {
        var headerSize = Unsafe.SizeOf<FuseInHeader>();
        var declared = (int)header.Len;

        if (declared < headerSize || declared > length)
        {
            throw new InvalidDataException(
                $"Request {header.Unique} declares {declared} bytes but {length} were read.");
        }

        var end = declared - header.TotalExtLen * 8;
        if (end < headerSize)
        {
            throw new InvalidDataException(
                $"Request {header.Unique} declares more extension bytes than it carries.");
        }

        return scope.Buffer.AsMemory(headerSize, end - headerSize);
    }

    /// <summary>Reads a fixed-layout request struct, failing the request if it is truncated.</summary>
    private bool TryDecode<T>(RequestScope scope, ReadOnlySpan<byte> payload, out T value)
        where T : unmanaged
    {
        if (payload.Length < Unsafe.SizeOf<T>())
        {
            _logger?.LogWarning("Request {Unique} payload is {Actual} bytes, expected at least {Expected}.",
                scope.Unique, payload.Length, Unsafe.SizeOf<T>());
            scope.ReplyError(Errno.EINVAL);
            Finish(scope);
            value = default;
            return false;
        }

        value = MemoryMarshal.Read<T>(payload);
        return true;
    }

    /// <summary>
    /// Reads a struct from a payload that may be shorter than the current definition, zero-filling
    /// the fields the sender did not send.
    /// </summary>
    private static T DecodeTolerant<T>(ReadOnlySpan<byte> payload) where T : unmanaged
    {
        T value = default;
        var target = MemoryMarshal.AsBytes(new Span<T>(ref value));
        payload[..Math.Min(payload.Length, target.Length)].CopyTo(target);
        return value;
    }

    /// <summary>
    /// Extracts a NUL-terminated name from <paramref name="payload"/> starting at
    /// <paramref name="offset"/>.
    /// </summary>
    /// <remarks>
    /// The returned memory is a window into the pooled request buffer, so it is only valid until
    /// the handler's <see cref="ValueTask"/> completes. The terminating NUL is excluded: FUSE
    /// names are byte strings, and callers should not have to strip it.
    /// </remarks>
    private bool TryReadName(RequestScope scope, ReadOnlyMemory<byte> payload, int offset,
        out ReadOnlyMemory<byte> name)
    {
        name = default;

        if (offset > payload.Length)
        {
            scope.ReplyError(Errno.EINVAL);
            Finish(scope);
            return false;
        }

        var region = payload[offset..];
        var terminator = region.Span.IndexOf((byte)0);

        if (terminator <= 0)
        {
            // Zero means an empty name, which is never a valid path component; -1 means the kernel
            // sent an unterminated string, which is a protocol violation either way.
            scope.ReplyError(Errno.EINVAL);
            Finish(scope);
            return false;
        }

        name = region[..terminator];
        return true;
    }

    /// <summary>Handles the result of a filesystem handler, on whichever path it took.</summary>
    private void Complete(ValueTask task, RequestScope scope)
    {
        if (task.IsCompleted)
        {
            try
            {
                // Observes the result even when already complete, so a synchronously-thrown
                // exception is not swallowed.
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Fail(scope, ex);
            }

            Finish(scope);
            return;
        }

        // The handler went asynchronous, so it now outlives this call. Registering it before the
        // continuation is wired up means teardown can never observe a gap where the request is
        // running but uncounted.
        EnterPending();
        _ = AwaitCompletion(task, scope);
    }

    private async Task AwaitCompletion(ValueTask task, RequestScope scope)
    {
        try
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(scope, ex);
            }

            Finish(scope);
        }
        finally
        {
            ExitPending();
        }
    }

    private void EnterPending()
    {
        lock (_pendingGate)
        {
            if (++_pending == 1 && !_drainedDisposed)
            {
                _drained.Reset();
            }
        }
    }

    private void ExitPending()
    {
        lock (_pendingGate)
        {
            // The disposed check shares this lock with Dispose, so a handler that outlives a
            // timed-out drain cannot signal a disposed event. Without it, the one scenario the
            // session warns about would also throw from a fire-and-forget continuation.
            if (--_pending == 0 && !_drainedDisposed)
            {
                _drained.Set();
            }
        }
    }

    /// <summary>
    /// Blocks until every asynchronous handler has finished, or the timeout expires.
    /// </summary>
    /// <returns>False if handlers were still running when the timeout expired.</returns>
    /// <remarks>
    /// Only sound once the reader thread has stopped. While requests are still arriving the
    /// counter can return to zero between two of them, so a waiter could observe a drained state
    /// that is immediately undone. During shutdown no new request can start, which makes the
    /// observation final.
    /// </remarks>
    public bool WaitForPendingHandlers(TimeSpan timeout) => _drained.Wait(timeout);

    public void Dispose()
    {
        lock (_pendingGate)
        {
            _drainedDisposed = true;
            _drained.Dispose();
        }

        // A handshake that failed with nobody awaiting it — a session torn down without its
        // start-up being observed — would otherwise reach the finalizer as an unobserved task
        // exception. Reading the property marks it observed; the failure has already been logged.
        _ = _handshake.Task.Exception;
    }

    private void Fail(RequestScope scope, Exception exception) =>
        Fail(scope, null, exception);

    private void Fail(RequestScope scope, FuseOpCode? opCode, Exception exception)
    {
        _logger?.LogError(exception, "Handler for request {Unique} ({OpCode}) threw.", scope.Unique,
            opCode?.ToString() ?? "unknown");

        // If the handler already replied, the scope's latch drops this and the caller keeps the
        // result it was given.
        try
        {
            scope.ReplyError(Errno.EIO);
        }
        catch (Exception replyFailure)
        {
            _logger?.LogError(replyFailure, "Failed to send the error reply for request {Unique}.",
                scope.Unique);
        }
    }

    /// <summary>Answers the request if the handler did not, and recycles its buffer.</summary>
    private void Finish(RequestScope scope)
    {
        try
        {
            scope.EnsureReplied();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to finalise request {Unique}.", scope.Unique);
        }

        _pool.Return(scope);
    }
}
