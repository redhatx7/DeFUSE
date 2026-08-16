using DeFUSE.Abi;

namespace DeFUSE.Session;

/// <summary>
/// Tunables for a <see cref="FuseSession"/>, fixed before the session starts.
/// </summary>
public sealed class FuseSessionOptions
{
    /// <summary>The kernel's hard ceiling on <c>max_pages</c> (<c>FUSE_MAX_MAX_PAGES</c>).</summary>
    internal const int MaxPagesLimit = 256;

    /// <summary>
    /// Pages per request when <see cref="FuseInitFlags.MaxPages"/> is not available
    /// (<c>FUSE_DEFAULT_MAX_PAGES_PER_REQ</c>).
    /// </summary>
    internal const int DefaultPagesPerRequest = 32;

    private uint _maxWrite = 1024 * 1024;

    /// <summary>
    /// Largest WRITE payload the filesystem will accept, in bytes. Defaults to 1 MiB.
    /// </summary>
    /// <remarks>
    /// This also sizes every request buffer, so it is a direct multiplier on resident memory:
    /// the pool can hold up to <see cref="MaxPooledRequests"/> buffers of
    /// <c>MaxWrite + 4096</c> bytes. The kernel may clamp the value downward during the handshake
    /// — without <see cref="FuseInitFlags.MaxPages"/> it caps requests at 128 KiB — but it will
    /// never raise it.
    /// </remarks>
    public uint MaxWrite
    {
        get => _maxWrite;
        set
        {
            var ceiling = (uint)(MaxPagesLimit * Environment.SystemPageSize);
            if (value < FuseProtocol.MinReadBuffer || value > ceiling)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    $"MaxWrite must be between {FuseProtocol.MinReadBuffer} and {ceiling} bytes.");
            }

            _maxWrite = value;
        }
    }

    /// <summary>Readahead window to request from the kernel, in bytes. Defaults to 128 KiB.</summary>
    public uint MaxReadAhead { get; set; } = 128 * 1024;

    /// <summary>Maximum background requests the kernel may have outstanding. Defaults to 12.</summary>
    public ushort MaxBackground { get; set; } = 12;

    /// <summary>
    /// Outstanding background requests at which the kernel considers the filesystem congested.
    /// Zero, the default, leaves the kernel's own choice in place.
    /// </summary>
    public ushort CongestionThreshold { get; set; }

    /// <summary>Timestamp granularity in nanoseconds. Defaults to 1.</summary>
    public uint TimeGranularity { get; set; } = 1;

    /// <summary>
    /// Capabilities to request during the handshake. What is actually enabled is the intersection
    /// of this and what the kernel offers.
    /// </summary>
    /// <remarks>
    /// The default set is deliberately conservative — it contains only capabilities this library
    /// fully implements. In particular <see cref="FuseInitFlags.DoReadDirPlus"/> is absent, so the
    /// kernel never sends READDIRPLUS and the plain READDIR path is always used.
    /// </remarks>
    public FuseInitFlags Capabilities { get; set; } =
        FuseInitFlags.AsyncRead
        | FuseInitFlags.BigWrites
        | FuseInitFlags.MaxPages
        | FuseInitFlags.ParallelDirOps
        | FuseInitFlags.AsyncDio;

    /// <summary>
    /// Upper bound on request buffers retained by the pool between requests. Defaults to 32.
    /// </summary>
    /// <remarks>
    /// Buffers beyond this are dropped for the GC rather than kept, so a burst of concurrent
    /// requests does not pin its peak footprint for the life of the process.
    /// </remarks>
    public int MaxPooledRequests { get; set; } = 32;

    /// <summary>Size of one request buffer: the advertised <see cref="MaxWrite"/> plus headroom.</summary>
    internal int RequestBufferSize => (int)MaxWrite + FuseProtocol.BufferHeaderSize;
}
