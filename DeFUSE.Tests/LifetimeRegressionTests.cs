using DeFUSE.Abi;
using DeFUSE.FileSystem;
using DeFUSE.Session;
using Microsoft.Extensions.Logging;

namespace DeFUSE.Tests;

/// <summary>
/// Regressions for three defects found by adversarial review of the request lifecycle.
/// </summary>
public class LifetimeRegressionTests
{
    /// <summary>Captures log records so a test can assert nothing was reported as an error.</summary>
    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Records { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Records)
            {
                Records.Add((logLevel, formatter(state, exception), exception));
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    /* ---------- EnsureReplied must not trip the double-reply guard ---------- */

    private sealed class NormalFileSystem : FuseFileSystemBase
    {
        public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply)
        {
            reply.Ok(new FuseAttr { Ino = context.NodeId, Mode = StatMode.RegularFile }, TimeSpan.Zero);
            return default;
        }
    }

    /// <summary>
    /// A request the handler answered normally must not be reported as a defect.
    /// </summary>
    /// <remarks>
    /// <see cref="RequestScope.EnsureReplied"/> used to call the reply path unconditionally, which
    /// hit the duplicate-reply latch on every successfully-served request and threw in DEBUG
    /// builds. The dispatcher caught and logged it, so the wire was never wrong and the suite
    /// stayed green — the damage was an exception plus an error log per request, and a
    /// double-reply guard that could no longer distinguish a real bug from the happy path.
    /// </remarks>
    [Fact]
    public void NormallyAnsweredRequestsLogNoErrors()
    {
        var logger = new CapturingLogger();
        using var harness = new DispatcherHarness(new NormalFileSystem(), logger: logger);

        for (var i = 0; i < 5; i++)
        {
            var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn());
            Assert.Equal(0, ReplyBytes.Errno(reply));
        }

        var errors = logger.Records.Where(r => r.Level >= LogLevel.Error).ToArray();

        Assert.True(errors.Length == 0,
            "Serving a request logged an error: " +
            string.Join("; ", errors.Select(e => $"{e.Message} :: {e.Exception?.GetType().Name}")));
    }

    /// <summary>The guard must still fire when a handler genuinely replies twice.</summary>
    private sealed class DoubleReplyFileSystem : FuseFileSystemBase
    {
        public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply)
        {
            reply.Ok(new FuseAttr(), TimeSpan.Zero);
            reply.Ok(new FuseAttr(), TimeSpan.Zero);
            return default;
        }
    }

    [Fact]
    public void AGenuineDoubleReplyIsStillDetected()
    {
        var logger = new CapturingLogger();
        using var harness = new DispatcherHarness(new DoubleReplyFileSystem(), logger: logger);

        harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn());

#if DEBUG
        Assert.Contains(logger.Records, r => r.Level >= LogLevel.Error);
#endif
    }

    /* ---------- FORGET must not return its buffer to the pool twice ---------- */

    /// <summary>
    /// A malformed FORGET must not recycle its buffer twice.
    /// </summary>
    /// <remarks>
    /// <c>TryDecode</c> already answers and finishes the request on failure. The FORGET case used
    /// to fall through to a second <c>Finish</c>, enqueuing one scope into the pool twice — after
    /// which two concurrent requests would be handed the same buffer, and an async handler holding
    /// a window into it would read another request's bytes.
    /// </remarks>
    [Fact]
    public void TruncatedForgetDoesNotRecycleItsBufferTwice()
    {
        using var harness = new DispatcherHarness(new NormalFileSystem());

        // fuse_forget_in is 8 bytes; send 4.
        harness.Send(FuseOpCode.Forget, nodeId: 9, new byte[] { 0, 0, 0, 0 });

        var first = harness.Pool.Rent();
        var second = harness.Pool.Rent();

        Assert.NotSame(first, second);
        Assert.NotSame(first.Buffer, second.Buffer);
    }

    [Fact]
    public void WellFormedForgetRecyclesItsBufferExactlyOnce()
    {
        using var harness = new DispatcherHarness(new NormalFileSystem());

        harness.Send(FuseOpCode.Forget, nodeId: 9, new FuseForgetIn { NLookup = 1 });

        var first = harness.Pool.Rent();
        var second = harness.Pool.Rent();

        Assert.NotSame(first, second);
    }

    /* ---------- teardown must wait for asynchronous handlers ---------- */

    private sealed class SlowFileSystem : FuseFileSystemBase
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public override async ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply)
        {
            await _release.Task.ConfigureAwait(false);
            reply.Ok(new FuseAttr { Ino = context.NodeId }, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// An in-flight asynchronous handler must keep teardown waiting.
    /// </summary>
    /// <remarks>
    /// Its reply writes to the device descriptor from a thread-pool continuation, so closing the
    /// descriptor first would write to a number the process no longer owns — one the kernel may
    /// have already reissued to an unrelated file. Stopping the reader thread proves nothing about
    /// these: the reader hands ownership of each request away and immediately loops.
    /// </remarks>
    [Fact]
    public void PendingAsyncHandlersKeepTeardownWaiting()
    {
        var fs = new SlowFileSystem();
        using var harness = new DispatcherHarness(fs);

        harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn());

        // The handler is parked, so the drain must refuse to complete.
        Assert.False(harness.WaitForPendingHandlers(TimeSpan.FromMilliseconds(200)));

        fs.Release();

        // Once it finishes, the drain completes.
        Assert.True(harness.WaitForPendingHandlers(TimeSpan.FromSeconds(10)));

        var reply = harness.ReadReply();
        Assert.NotEmpty(reply);
        Assert.Equal(0, ReplyBytes.Errno(reply));
    }

    /// <summary>
    /// A handler that finishes after a timed-out drain must not fault on the disposed signal.
    /// </summary>
    /// <remarks>
    /// This is the one path where the session gives up waiting, so it is exactly the path that must
    /// not add an exception of its own. Freedom from <see cref="ObjectDisposedException"/> comes
    /// from the pending counter and the event being disposed under one lock, which cannot be
    /// asserted from outside; this test drives the sequence so the path is at least exercised and
    /// the reply is shown to still complete.
    /// </remarks>
    [Fact]
    public async Task AHandlerFinishingAfterDisposeStillCompletes()
    {
        var fs = new SlowFileSystem();
        using var harness = new DispatcherHarness(fs);

        harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn());

        // The drain gives up while the handler is still parked.
        Assert.False(harness.WaitForPendingHandlers(TimeSpan.FromMilliseconds(100)));
        harness.DisposeDispatcher();

        fs.Release();

        byte[] reply = [];
        for (var attempt = 0; attempt < 100 && reply.Length == 0; attempt++)
        {
            await Task.Delay(20);
            reply = harness.ReadReply();
        }

        Assert.NotEmpty(reply);
        Assert.Equal(0, ReplyBytes.Errno(reply));
    }

    [Fact]
    public void SynchronousHandlersLeaveNothingPending()
    {
        using var harness = new DispatcherHarness(new NormalFileSystem());

        harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn());

        Assert.True(harness.WaitForPendingHandlers(TimeSpan.Zero));
    }

    /// <summary>A handler that throws asynchronously must still clear the pending count.</summary>
    private sealed class AsyncThrowingFileSystem : FuseFileSystemBase
    {
        public override async ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply)
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        }
    }

    [Fact]
    public async Task AnAsyncHandlerThatThrowsStillClearsThePendingCount()
    {
        using var harness = new DispatcherHarness(new AsyncThrowingFileSystem());

        // Read the reply through the path-agnostic helper: a handler that merely yields can finish
        // before the dispatcher inspects its ValueTask, so the reply may already be on the wire.
        var reply = await harness.SendAndAwaitReply(FuseOpCode.GetAttr, FuseProtocol.RootId,
            new FuseGetAttrIn());

        Assert.True(harness.WaitForPendingHandlers(TimeSpan.FromSeconds(10)));

        Assert.NotEmpty(reply);
        Assert.Equal(Errno.EIO, ReplyBytes.Errno(reply));
    }
}
