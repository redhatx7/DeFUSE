using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeFUSE.Abi;
using DeFUSE.FileSystem;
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
    private readonly RequestScopePool _pool;
    private readonly ILogger? _logger;

    private volatile bool _initialized;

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
        RequestScopePool pool, ILogger? logger)
    {
        _fileSystem = fileSystem;
        _options = options;
        _pool = pool;
        _logger = logger;
    }

    /// <summary>The negotiated connection, available once INIT has completed.</summary>
    public FuseConnectionInfo? Connection { get; private set; }

    /// <summary>Set when the kernel sends DESTROY; the read loop stops afterwards.</summary>
    public volatile bool Destroyed;

    /// <summary>
    /// Dispatches the request currently held in <paramref name="scope"/>.
    /// </summary>
    /// <remarks>Always returns the scope to the pool, on every path including exceptions.</remarks>
    public void Dispatch(RequestScope scope, FuseChannel channel, in FuseInHeader header, int length)
    {
        var opCode = (FuseOpCode)header.OpCode;

        // FORGET and BATCH_FORGET are the only operations the protocol forbids answering. Telling
        // the scope up front means every reply path below becomes a no-op for them, rather than
        // each one having to remember.
        var needsReply = opCode is not (FuseOpCode.Forget or FuseOpCode.BatchForget);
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

            Route(scope, opCode, context, payload);
        }
        catch (Exception ex)
        {
            Fail(scope, opCode, ex);
            Finish(scope);
        }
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
                Destroyed = true;
                Complete(HandleDestroy(scope), scope);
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
                var size = Math.Min(input.Size, (uint)_options.RequestBufferSize);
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

    private async ValueTask HandleInit(RequestScope scope, FuseInitIn request)
    {
        var outcome = FuseInitNegotiator.Negotiate(request, _options, out var versionReply,
            out var replySize, out var connection);

        switch (outcome)
        {
            case InitOutcome.Unsupported:
                _logger?.LogError(
                    "Kernel FUSE protocol {Major}.{Minor} is not supported by this library.",
                    request.Major, request.Minor);
                scope.ReplyError(Errno.EPROTO);
                return;

            case InitOutcome.VersionDowngrade:
                _logger?.LogInformation(
                    "Kernel offered FUSE {Major}.{Minor}; advertising {OurMajor}.{OurMinor} and awaiting its retry.",
                    request.Major, request.Minor, FuseProtocol.KernelVersion,
                    FuseProtocol.KernelMinorVersion);
                scope.ReplyTruncated(versionReply, replySize);
                return;

            case InitOutcome.Established:
            default:
                await _fileSystem.Init(connection!).ConfigureAwait(false);

                var reply = FuseInitNegotiator.BuildReply(connection!);
                Connection = connection;

                // Marked established before the reply goes out: once the kernel has it, requests
                // can arrive immediately.
                _initialized = true;

                _logger?.LogInformation(
                    "FUSE {Major}.{Minor} established; max_write={MaxWrite}, capabilities={Capabilities}.",
                    reply.Major, reply.Minor, reply.MaxWrite, connection!.EnabledCapabilities);

                scope.ReplyTruncated(reply, replySize);
                return;
        }
    }

    private async ValueTask HandleDestroy(RequestScope scope)
    {
        await _fileSystem.Destroy().ConfigureAwait(false);
        scope.ReplyEmpty();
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
