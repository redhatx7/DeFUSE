using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeFUSE.Abi;
using DeFUSE.FileSystem;
using DeFUSE.Mount;
using DeFUSE.Session;
using Microsoft.Extensions.Logging;

namespace DeFUSE.Tests;

/// <summary>
/// Drives raw FUSE request bytes through the real dispatcher and captures the reply bytes.
/// </summary>
/// <remarks>
/// Nothing here is a stand-in: the request is assembled exactly as the kernel would frame it, the
/// dispatcher under test is the production one, and the reply travels through the same
/// <c>writev</c> path. Only the descriptor is a pipe rather than <c>/dev/fuse</c>, so the whole
/// suite runs without a mount, without root, and inside a sandbox.
/// </remarks>
internal sealed class DispatcherHarness : IDisposable
{
    /// <summary>
    /// The uid every request carries unless a test says otherwise, and the uid the session is
    /// owned by.
    /// </summary>
    /// <remarks>
    /// Pinned rather than taken from <c>geteuid()</c>. The ACL check compares the two, so deriving
    /// the owner from the machine would make every request-level test in this suite pass or fail
    /// depending on who ran it.
    /// </remarks>
    public const uint DefaultUid = 1000;

    private readonly PipeChannel _pipe = new();
    private readonly RequestScopePool _pool;
    private readonly FuseDispatcher _dispatcher;
    private ulong _nextUnique = 1;

    public DispatcherHarness(IFuseFileSystem fileSystem, FuseSessionOptions? options = null,
        bool performHandshake = true, ILogger? logger = null,
        FuseSessionAcl acl = FuseSessionAcl.Owner, uint ownerUid = DefaultUid)
    {
        Options = options ?? new FuseSessionOptions();
        Settings = new SessionSettings(Options.MaxWrite, acl, ownerUid);
        _pool = new RequestScopePool(Settings.RequestBufferSize, Options.MaxPooledRequests);
        _dispatcher = new FuseDispatcher(fileSystem, Options, Settings, _pool, logger);

        if (performHandshake)
        {
            Handshake();
        }
    }

    /// <summary>The pool backing this harness, for tests that assert on buffer recycling.</summary>
    public RequestScopePool Pool => _pool;

    /// <summary>What the dispatcher under test was given.</summary>
    public SessionSettings Settings { get; }

    /// <summary>Completes with the negotiated connection, or faults if the handshake failed.</summary>
    public Task<FuseConnectionInfo> Initialized => _dispatcher.Initialized;

    /// <summary>Blocks until asynchronous handlers have finished.</summary>
    public bool WaitForPendingHandlers(TimeSpan timeout) =>
        _dispatcher.WaitForPendingHandlers(timeout);

    public FuseSessionOptions Options { get; }

    public FuseConnectionInfo? Connection => _dispatcher.Connection;

    public bool Destroyed => _dispatcher.Destroyed;

    /// <summary>Performs a normal INIT exchange and returns the reply bytes.</summary>
    public byte[] Handshake(FuseInitFlags kernelFlags = FuseInitFlags.MaxPages |
                                                        FuseInitFlags.AsyncRead)
    {
        var request = new FuseInitIn
        {
            Major = FuseProtocol.KernelVersion,
            Minor = FuseProtocol.KernelMinorVersion,
            MaxReadAhead = 128 * 1024,
            Flags = kernelFlags.Low(),
            Flags2 = kernelFlags.High(),
        };

        return Send(FuseOpCode.Init, nodeId: 0, Serialize(request));
    }

    /// <summary>Sends one request and returns whatever bytes came back, if any.</summary>
    /// <param name="uid">
    /// The calling uid the kernel would put in the header. Defaults to
    /// <see cref="DefaultUid"/>, which is the session owner, so the ACL lets it through.
    /// </param>
    public byte[] Send(FuseOpCode opCode, ulong nodeId, ReadOnlySpan<byte> payload,
        ushort totalExtLen = 0, uint uid = DefaultUid)
    {
        var scope = _pool.Rent();
        var headerSize = Unsafe.SizeOf<FuseInHeader>();
        var length = headerSize + payload.Length;

        var header = new FuseInHeader
        {
            Len = (uint)length,
            OpCode = (uint)opCode,
            Unique = _nextUnique++,
            NodeId = nodeId,
            Uid = uid,
            Gid = 1000,
            Pid = 4242,
            TotalExtLen = totalExtLen,
        };

        MemoryMarshal.Write(scope.Buffer, in header);
        payload.CopyTo(scope.Buffer.AsSpan(headerSize));

        _dispatcher.Dispatch(scope, _pipe.Channel, header, length);

        return _pipe.ReadWritten();
    }

    /// <summary>Sends a request whose payload is a request struct.</summary>
    public byte[] Send<T>(FuseOpCode opCode, ulong nodeId, in T payload,
        uint uid = DefaultUid) where T : unmanaged =>
        Send(opCode, nodeId, Serialize(payload), totalExtLen: 0, uid);

    /// <summary>The unique the next <see cref="Send"/> will use.</summary>
    public ulong NextUnique => _nextUnique;

    /// <summary>
    /// Drains whatever is on the wire now, for handlers that reply after the dispatcher returned.
    /// </summary>
    public byte[] ReadReply() => _pipe.ReadWritten();

    /// <summary>
    /// Sends a request and returns its reply, whichever path the handler took.
    /// </summary>
    /// <remarks>
    /// A handler is not obliged to be reliably asynchronous. One that only yields may finish
    /// before the dispatcher inspects its <see cref="ValueTask"/>, in which case the reply is
    /// already on the wire when <see cref="Send"/> returns and polling afterwards would find an
    /// empty pipe. Tests that care about the reply rather than the path should use this.
    /// </remarks>
    public async Task<byte[]> SendAndAwaitReply<T>(FuseOpCode opCode, ulong nodeId, T payload,
        TimeSpan? timeout = null) where T : unmanaged
    {
        var reply = Send(opCode, nodeId, Serialize(payload));
        if (reply.Length > 0)
        {
            return reply;
        }

        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);

            reply = _pipe.ReadWritten();
            if (reply.Length > 0)
            {
                return reply;
            }
        }

        return [];
    }

    public static byte[] Serialize<T>(in T value) where T : unmanaged
    {
        var bytes = new byte[Unsafe.SizeOf<T>()];
        MemoryMarshal.Write(bytes, in value);
        return bytes;
    }

    /// <summary>A NUL-terminated name, as the kernel appends it to a request.</summary>
    public static byte[] NameBytes(string name) =>
        [.. System.Text.Encoding.UTF8.GetBytes(name), 0];

    /// <summary>
    /// Disposes only the dispatcher, as the session does after a drain that timed out.
    /// </summary>
    public void DisposeDispatcher() => _dispatcher.Dispose();

    /// <summary>Runs the filesystem's teardown callback, as <c>FuseSession.Dispose</c> does.</summary>
    public void RunFileSystemDestroy() =>
        _dispatcher.RunFileSystemDestroy(TimeSpan.FromSeconds(5));

    public void Dispose()
    {
        // Mirrors the session's teardown order, so a dispatcher-level test observes Destroy at the
        // same point a real mount would.
        RunFileSystemDestroy();
        _dispatcher.Dispose();
        _pipe.Dispose();
    }
}

/// <summary>Reads the fields of a captured reply.</summary>
internal static class ReplyBytes
{
    public const int HeaderSize = 16;

    public static uint Length(byte[] reply) =>
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(0, 4));

    /// <summary>The errno the reply carries, as a positive number. Zero means success.</summary>
    public static int Errno(byte[] reply) =>
        -System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(4, 4));

    public static ulong Unique(byte[] reply) =>
        System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(reply.AsSpan(8, 8));

    public static ReadOnlySpan<byte> Payload(byte[] reply) => reply.AsSpan(HeaderSize);

    public static T PayloadAs<T>(byte[] reply) where T : unmanaged =>
        MemoryMarshal.Read<T>(Payload(reply));
}
