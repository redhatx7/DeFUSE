using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeFUSE.Abi;

namespace DeFUSE.Session;

/// <summary>
/// Everything one in-flight request owns: its buffer, the identity needed to answer it, and the
/// exactly-once reply latch.
/// </summary>
/// <remarks>
/// The reply handles handed to filesystem code are <c>readonly struct</c>s that carry nothing but a
/// reference to one of these. That keeps them free to allocate and free to capture in an async
/// closure, while the mutable state that actually needs guarding lives here, on an object that is
/// pooled and therefore costs nothing after warm-up.
/// </remarks>
internal sealed class RequestScope
{
    private int _replied;
    private byte[]? _scratch;

    /// <remarks>
    /// Uninitialised on purpose. The buffer is past the Large Object Heap threshold for any
    /// realistic <c>max_write</c>, and the first thing done with it is a <c>read(2)</c> that
    /// overwrites the part that gets used — so zeroing it is a large memset whose result is
    /// discarded. Nothing reads beyond the length that read returns.
    /// </remarks>
    internal RequestScope(int bufferSize) =>
        Buffer = GC.AllocateUninitializedArray<byte>(bufferSize);

    /// <summary>The request as read from the device: header followed by the operation payload.</summary>
    public byte[] Buffer { get; }

    public FuseChannel Channel { get; private set; } = null!;

    /// <summary>The <c>unique</c> of the request being served.</summary>
    public ulong Unique { get; private set; }

    /// <summary>
    /// False for FORGET and BATCH_FORGET, which the protocol says must never be answered.
    /// </summary>
    public bool NeedsReply { get; private set; }

    /// <summary>Bytes accumulated in the scratch buffer by a variable-length reply builder.</summary>
    public int ScratchLength { get; set; }

    /// <summary>Usable size of the scratch buffer, as requested by <see cref="RentScratch"/>.</summary>
    public int ScratchCapacity { get; private set; }

    /// <summary>The scratch buffer, clipped to <see cref="ScratchCapacity"/>.</summary>
    public Span<byte> ScratchSpan =>
        _scratch is null ? Span<byte>.Empty : _scratch.AsSpan(0, ScratchCapacity);

    public void Initialize(FuseChannel channel, ulong unique, bool needsReply)
    {
        Channel = channel;
        Unique = unique;
        NeedsReply = needsReply;
        _replied = 0;
        ScratchLength = 0;
    }

    /// <summary>
    /// Rents a scratch buffer for building a variable-length reply (directory listings, xattr
    /// name lists). Released automatically when the scope returns to its pool.
    /// </summary>
    public Span<byte> RentScratch(int size)
    {
        if (_scratch is null || _scratch.Length < size)
        {
            if (_scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(_scratch);
            }

            _scratch = ArrayPool<byte>.Shared.Rent(size);
        }

        ScratchLength = 0;
        ScratchCapacity = size;
        return _scratch.AsSpan(0, size);
    }

    /// <summary>The scratch content accumulated so far.</summary>
    public ReadOnlySpan<byte> ScratchContent =>
        _scratch is null ? ReadOnlySpan<byte>.Empty : _scratch.AsSpan(0, ScratchLength);

    /// <summary>Replies with a fixed-layout kernel reply struct.</summary>
    public void Reply<T>(in T payload) where T : unmanaged
    {
        // Reinterpreted in place rather than copied to a temporary: the struct is already laid out
        // exactly as the wire format requires.
        var bytes = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in payload)), Unsafe.SizeOf<T>());
        Complete(0, bytes);
    }

    /// <summary>Replies with a reply struct truncated to <paramref name="length"/> bytes.</summary>
    /// <remarks>Used for the INIT handshake, where older kernels expect a shorter struct.</remarks>
    public void ReplyTruncated<T>(in T payload, int length) where T : unmanaged
    {
        var bytes = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in payload)), Unsafe.SizeOf<T>());
        Complete(0, bytes[..length]);
    }

    /// <summary>Replies with raw bytes (READ data, READLINK targets, directory listings).</summary>
    public void ReplyBytes(ReadOnlySpan<byte> payload) => Complete(0, payload);

    /// <summary>Replies with success and no payload.</summary>
    public void ReplyEmpty() => Complete(0, ReadOnlySpan<byte>.Empty);

    /// <summary>Replies with a failure. <paramref name="errno"/> is positive; the wire carries it negated.</summary>
    public void ReplyError(int errno)
    {
        if (errno <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(errno),
                errno, "An error reply needs a positive errno value.");
        }

        Complete(errno, ReadOnlySpan<byte>.Empty);
    }

    /// <summary>
    /// Called by the dispatcher once the handler has finished. A request that was never answered
    /// would hang the calling process forever, so it is failed with EIO instead.
    /// </summary>
    public void EnsureReplied()
    {
        // The latch is tested here, not left to Complete. Complete treats an already-set latch as
        // a double-reply bug and throws in DEBUG builds, so calling it unconditionally would
        // report every normally-answered request as a defect and bury real double replies in
        // noise. This runs only after the handler's ValueTask has completed, so the handler cannot
        // still be racing to reply.
        if (NeedsReply && Volatile.Read(ref _replied) == 0)
        {
            Complete(Errno.EIO, ReadOnlySpan<byte>.Empty);
        }
    }

    private void Complete(int errno, ReadOnlySpan<byte> payload)
    {
        if (!NeedsReply)
        {
            return;
        }

        if (Interlocked.Exchange(ref _replied, 1) != 0)
        {
            // A second reply would carry a `unique` the kernel has already retired and could be
            // matched against an unrelated request, so it is dropped rather than written. In debug
            // builds the filesystem bug is surfaced instead of being papered over.
#if DEBUG
            throw new InvalidOperationException(
                $"Request {Unique} was replied to more than once.");
#else
            return;
#endif
        }

        Channel.WriteReply(Unique, errno, payload);
    }

    internal void ReleaseScratch()
    {
        if (_scratch is null)
        {
            return;
        }

        ArrayPool<byte>.Shared.Return(_scratch);
        _scratch = null;
        ScratchLength = 0;
        ScratchCapacity = 0;
    }
}

/// <summary>
/// A bounded pool of <see cref="RequestScope"/> objects and their request buffers.
/// </summary>
/// <remarks>
/// Buffers are sized from the <c>max_write</c> the library advertises, not the negotiated value:
/// the INIT request itself arrives on the very first read, before anything has been negotiated.
/// The handshake can only confirm that figure or clamp it downward, never raise it.
/// </remarks>
internal sealed class RequestScopePool
{
    private readonly ConcurrentQueue<RequestScope> _available = new();
    private readonly int _bufferSize;
    private readonly int _maxRetained;
    private int _retained;

    public RequestScopePool(int bufferSize, int maxRetained)
    {
        _bufferSize = bufferSize;
        _maxRetained = maxRetained;
    }

    public int BufferSize => _bufferSize;

    /// <summary>Scopes currently held for reuse.</summary>
    public int Retained => Volatile.Read(ref _retained);

    /// <summary>
    /// Drops every retained scope, releasing its buffer to the GC.
    /// </summary>
    /// <remarks>
    /// Called when a session is disposed. Without it, a process that mounts and unmounts
    /// repeatedly leaves a pool's worth of Large Object Heap behind each time, reachable until the
    /// pool itself is collected. Dequeuing one at a time rather than assigning zero keeps the
    /// retained count honest if a scope is returned concurrently — which teardown makes impossible,
    /// but the accounting should not depend on that.
    /// </remarks>
    public void Clear()
    {
        while (_available.TryDequeue(out var scope))
        {
            Interlocked.Decrement(ref _retained);
            scope.ReleaseScratch();
        }
    }

    public RequestScope Rent()
    {
        if (_available.TryDequeue(out var scope))
        {
            Interlocked.Decrement(ref _retained);
            return scope;
        }

        return new RequestScope(_bufferSize);
    }

    public void Return(RequestScope scope)
    {
        scope.ReleaseScratch();

        // Past the cap the scope is simply dropped for the GC. Retaining every buffer produced by
        // a burst of concurrent requests would pin that peak for the process's lifetime.
        if (Interlocked.Increment(ref _retained) > _maxRetained)
        {
            Interlocked.Decrement(ref _retained);
            return;
        }

        _available.Enqueue(scope);
    }
}
