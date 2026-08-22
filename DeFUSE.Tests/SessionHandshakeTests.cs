using System.Diagnostics;
using DeFUSE.Abi;
using DeFUSE.FileSystem;
using DeFUSE.Mount;
using DeFUSE.Session;

namespace DeFUSE.Tests;

/// <summary>
/// Tests for the INIT handshake as the session performs it, before any request is served.
/// </summary>
/// <remarks>
/// The property being pinned is the one both reference implementations moved their handshakes out
/// of the serving loop to get: a filesystem whose <see cref="IFuseFileSystem.Init"/> fails must
/// fail the caller's start-up, rather than leaving a session that has begun and answers
/// <see cref="Errno.EIO"/> to everything for the life of the mount.
/// </remarks>
public class SessionHandshakeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class InitFileSystem(Func<FuseConnectionInfo, ValueTask>? onInit = null)
        : FuseFileSystemBase
    {
        public override ValueTask Init(FuseConnectionInfo connection) =>
            onInit?.Invoke(connection) ?? default;
    }

    private static FuseSession NewSession(FakeFuseDevice device, IFuseFileSystem fileSystem,
        FuseSessionOptions? options = null, FuseSessionAcl acl = FuseSessionAcl.Owner) =>
        new(device.SessionEnd, "/fake", acl, fileSystem, options, logger: null);

    /* ---------- the happy path ---------- */

    [Fact]
    public async Task RunAsyncNegotiatesBeforeItServes()
    {
        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem());

        var running = session.RunAsync();
        device.SendInit();

        var connection = await session.Ready.WaitAsync(Timeout);

        Assert.Equal(FuseProtocol.KernelVersion, connection.ProtocolMajor);
        Assert.Equal(FuseProtocol.KernelMinorVersion, connection.ProtocolMinor);
        Assert.Same(connection, session.Connection);

        var reply = device.ReadReply();
        Assert.Equal(0, ReplyBytes.Errno(reply));

        session.Stop();
        await running.WaitAsync(Timeout);
    }

    /// <summary>
    /// The point of the split: after the handshake the mount is negotiated and nothing is being
    /// served yet, so a caller can inspect the result and still decide not to start.
    /// </summary>
    [Fact]
    public async Task HandshakeAsyncCompletesWithoutServingAnything()
    {
        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem());

        var handshake = session.HandshakeAsync();
        device.SendInit();

        await handshake.WaitAsync(Timeout);
        Assert.Equal(0, ReplyBytes.Errno(device.ReadReply()));

        // Nothing is reading, so this request goes unanswered rather than being served.
        device.SendRequest(FuseOpCode.GetAttr, FuseProtocol.RootId,
            DispatcherHarness.Serialize(new FuseGetAttrIn()));

        Assert.Empty(device.ReadReply(TimeSpan.FromMilliseconds(250)));
    }

    /// <summary>Handshaking twice, or handshaking and then running, negotiates once.</summary>
    [Fact]
    public async Task TheHandshakeHappensOnlyOnce()
    {
        var initCalls = 0;

        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem(_ =>
        {
            Interlocked.Increment(ref initCalls);
            return default;
        }));

        var first = session.HandshakeAsync();
        var second = session.HandshakeAsync();
        device.SendInit();

        var running = session.RunAsync();

        Assert.Same(await first.WaitAsync(Timeout), await second.WaitAsync(Timeout));
        Assert.Equal(1, initCalls);

        session.Stop();
        await running.WaitAsync(Timeout);
    }

    /* ---------- failure ---------- */

    /// <summary>
    /// The regression this whole restructure exists for. Before it, the exception became an EIO
    /// reply, the session stayed up with <c>Connection</c> null forever, and the task the caller
    /// was holding never faulted.
    /// </summary>
    [Fact]
    public async Task AThrowingInitFailsTheCallerAndAnswersEProto()
    {
        using var device = new FakeFuseDevice();
        using var session = NewSession(device,
            new InitFileSystem(_ => throw new InvalidOperationException("no backing store")));

        var running = session.RunAsync();
        device.SendInit();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => running.WaitAsync(Timeout));
        Assert.Equal("no backing store", thrown.Message);

        Assert.Equal(Errno.EPROTO, ReplyBytes.Errno(device.ReadReply()));
        Assert.Null(session.Connection);
    }

    [Fact]
    public async Task FuseInitExceptionChoosesTheErrnoOnTheWire()
    {
        using var device = new FakeFuseDevice();
        using var session = NewSession(device,
            new InitFileSystem(_ => throw new FuseInitException(Errno.ENOTSUP)));

        var running = session.RunAsync();
        device.SendInit();

        await Assert.ThrowsAsync<FuseInitException>(() => running.WaitAsync(Timeout));
        Assert.Equal(Errno.ENOTSUP, ReplyBytes.Errno(device.ReadReply()));
    }

    [Fact]
    public async Task AnUnsupportedKernelFailsTheCaller()
    {
        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem());

        var running = session.RunAsync();
        device.SendInit(major: 6, minor: 0);

        await Assert.ThrowsAsync<FuseInitException>(() => running.WaitAsync(Timeout));
        Assert.Equal(Errno.EPROTO, ReplyBytes.Errno(device.ReadReply()));
    }

    /// <summary>A device that closes before INIT must fail, not wait forever.</summary>
    [Fact]
    public async Task ADeviceThatClosesBeforeInitFailsTheCaller()
    {
        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem());

        var running = session.RunAsync();
        device.Disconnect();

        await Assert.ThrowsAsync<IOException>(() => running.WaitAsync(Timeout));
    }

    /// <summary>
    /// Disposing while the handshake is still outstanding stops it, and the stop is what
    /// <see cref="FuseSession.Ready"/> reports.
    /// </summary>
    [Fact]
    public async Task DisposingDuringTheHandshakeReleasesAnyoneAwaitingReady()
    {
        using var device = new FakeFuseDevice();
        var session = NewSession(device, new InitFileSystem());

        var ready = session.Ready;
        _ = session.HandshakeAsync();

        session.Dispose();

        await Assert.ThrowsAsync<OperationCanceledException>(() => ready.WaitAsync(Timeout));
    }

    /// <summary>
    /// The same guarantee for a session disposed without ever being started: nothing is going to
    /// complete the handshake, so awaiting it must fail rather than hang.
    /// </summary>
    [Fact]
    public async Task DisposingAnUnstartedSessionReleasesAnyoneAwaitingReady()
    {
        using var device = new FakeFuseDevice();
        var session = NewSession(device, new InitFileSystem());

        var ready = session.Ready;
        session.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => ready.WaitAsync(Timeout));
    }

    /// <summary>
    /// Tearing down the instant the handshake lands must leave no thread behind.
    /// </summary>
    /// <remarks>
    /// A regression test with a specific failure in mind. The reader is started from a
    /// continuation of the handshake, so a caller that awaits <see cref="FuseSession.Ready"/> and
    /// disposes immediately is racing that start. Losing the race once left a thread blocked in
    /// <c>poll(2)</c> on descriptors teardown had already closed — closing a descriptor does not
    /// wake a poll already waiting on it — and when those numbers were reissued to the next mount,
    /// the stranded thread consumed its requests and left it hung with no reply to its own
    /// handshake. Repeated because the outcome depends on which continuation the pool runs first.
    /// </remarks>
    [Fact]
    public async Task DisposingTheMomentTheHandshakeLandsStrandsNothing()
    {
        var threadsBefore = Process.GetCurrentProcess().Threads.Count;

        for (var i = 0; i < 20; i++)
        {
            using var device = new FakeFuseDevice();
            var session = NewSession(device, new InitFileSystem());

            var running = session.RunAsync();
            device.SendInit();

            await session.Ready.WaitAsync(Timeout);
            session.Dispose();

            // Completes rather than faulting: the loop the caller asked for has stopped, which is
            // all this task promises.
            await running.WaitAsync(Timeout);
        }

        // Twenty stranded readers would show up here; ordinary pool movement will not.
        Assert.InRange(Process.GetCurrentProcess().Threads.Count, 0, threadsBefore + 10);
    }

    /* ---------- cancellation reaches the handshake on every path ---------- */

    /// <summary>
    /// A token handed to <see cref="FuseSession.RunAsync"/> is observed even when the handshake was
    /// already started by an earlier call that had no token.
    /// </summary>
    /// <remarks>
    /// Regression: the token used to be registered by whichever call started the handshake thread,
    /// so a second caller's token was silently dropped and cancelling did nothing at all.
    /// </remarks>
    [Fact]
    public async Task ATokenIsObservedEvenWhenTheHandshakeWasAlreadyStarted()
    {
        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem());
        using var shutdown = new CancellationTokenSource();

        _ = session.HandshakeAsync();
        var running = session.RunAsync(shutdown.Token);

        await shutdown.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Timeout));
    }

    /// <summary>
    /// Cancelling while the filesystem's <c>Init</c> is still running settles the caller.
    /// </summary>
    /// <remarks>
    /// Regression: the handshake reader exits as soon as INIT is decoded, which is before an
    /// asynchronous <c>Init</c> has returned. The token registration used to die with that thread,
    /// leaving nothing listening for the rest of the handshake.
    /// </remarks>
    [Fact]
    public async Task CancellingDuringASlowInitSettlesTheCaller()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();

        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        }));
        using var shutdown = new CancellationTokenSource();

        var running = session.RunAsync(shutdown.Token);
        device.SendInit();

        await entered.Task.WaitAsync(Timeout);
        await shutdown.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(Timeout));

        release.SetResult();
    }

    /// <summary>
    /// A failure in the handshake's tail must fault <see cref="FuseSession.Ready"/>, not strand it.
    /// </summary>
    /// <remarks>
    /// Regression, and the subtler of the pair. Everything after <c>HandshakePending</c> is cleared
    /// runs with the handshake reader already gone, so an exception there — here the reply write
    /// failing because the device went away during an asynchronous <c>Init</c> — had nothing left to
    /// report it. <c>Ready</c> stayed pending for the life of the process.
    /// </remarks>
    [Fact]
    public async Task AFailureAfterInitFaultsReadyRatherThanStrandingIt()
    {
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();

        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        }));

        var running = session.RunAsync();
        device.SendInit();

        await entered.Task.WaitAsync(Timeout);

        // The kernel goes away while Init is still running, so the INIT reply cannot be written.
        device.Disconnect();
        release.SetResult();

        await Assert.ThrowsAsync<IOException>(() => session.Ready.WaitAsync(Timeout));
        await Assert.ThrowsAsync<IOException>(() => running.WaitAsync(Timeout));
    }

    /* ---------- the version-downgrade retry ---------- */

    /// <summary>
    /// A kernel with a newer major version gets our version back and nothing else, then sends a
    /// second INIT at the lower version. The handshake has to survive the first exchange and pick
    /// up the second — the one reason it is a loop rather than a single read.
    /// </summary>
    [Fact]
    public async Task ANewerKernelIsAnsweredWithAVersionAndThenNegotiates()
    {
        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem());

        var running = session.RunAsync();

        device.SendInit(major: FuseProtocol.KernelVersion + 1, minor: 0);

        var versionOnly = device.ReadReply();
        Assert.Equal(0, ReplyBytes.Errno(versionOnly));
        Assert.Equal((uint)(ReplyBytes.HeaderSize + FuseProtocol.CompatInitOutSize),
            ReplyBytes.Length(versionOnly));
        Assert.False(session.Ready.IsCompleted);

        device.SendInit();

        var connection = await session.Ready.WaitAsync(Timeout);
        Assert.Equal(FuseProtocol.KernelVersion, connection.ProtocolMajor);
        Assert.Equal(0, ReplyBytes.Errno(device.ReadReply()));

        session.Stop();
        await running.WaitAsync(Timeout);
    }

    /* ---------- serving, once the handshake is done ---------- */

    [Fact]
    public async Task RequestsAreServedAfterTheHandshake()
    {
        using var device = new FakeFuseDevice();
        using var session = NewSession(device, new InitFileSystem());

        var running = session.RunAsync();
        device.SendInit();

        await session.Ready.WaitAsync(Timeout);
        Assert.Equal(0, ReplyBytes.Errno(device.ReadReply()));

        device.SendRequest(FuseOpCode.StatFs, FuseProtocol.RootId, ReadOnlySpan<byte>.Empty);

        var reply = device.ReadReply();
        Assert.Equal(0, ReplyBytes.Errno(reply));

        session.Stop();
        await running.WaitAsync(Timeout);
    }

    /// <summary>
    /// An asynchronous <c>Init</c> must still be waited for. The handshake reader stops as soon as
    /// INIT is decoded, so nothing else is watching that continuation.
    /// </summary>
    [Fact]
    public async Task AnAsynchronousInitIsAwaitedBeforeTheSessionIsReady()
    {
        var release = new TaskCompletionSource();

        using var device = new FakeFuseDevice();
        using var session = NewSession(device,
            new InitFileSystem(async _ => await release.Task));

        var running = session.RunAsync();
        device.SendInit();

        // No reply while Init is still running: the kernel is left waiting, as it should be.
        Assert.Empty(device.ReadReply(TimeSpan.FromMilliseconds(250)));
        Assert.False(session.Ready.IsCompleted);

        release.SetResult();

        await session.Ready.WaitAsync(Timeout);
        Assert.Equal(0, ReplyBytes.Errno(device.ReadReply()));

        session.Stop();
        await running.WaitAsync(Timeout);
    }
}
