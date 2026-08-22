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

    /// <summary>The largest <c>max_write</c> the FUSE ABI can express, whatever the kernel allows.</summary>
    internal static uint AbiMaxWriteCeiling => (uint)(MaxPagesLimit * Environment.SystemPageSize);

    /// <summary>
    /// The largest <c>max_write</c> the <i>running</i> kernel will honour.
    /// </summary>
    /// <remarks>
    /// <c>max_pages_limit</c> is a sysctl, so the real ceiling is a property of the machine rather
    /// than of the ABI, and asking beats assuming — the same discipline go-fuse applies in
    /// <c>getMaxWrite()</c>. The file arrived in Linux 6.6; every failure to read it, including its
    /// absence, falls back to <see cref="MaxPagesLimit"/>, which is the value the kernel used
    /// before it became tunable.
    /// <para>
    /// Read once per process. A session resolves against this at construction
    /// (<c>SessionSettings.Resolve</c>), not at property-set time, so an administrator lowering the
    /// sysctl narrows what a mount advertises rather than making previously valid code throw.
    /// </para>
    /// </remarks>
    internal static readonly uint KernelMaxWriteCeiling = ReadKernelMaxWriteCeiling();

    private uint _maxWrite = 128 * 1024;

    /// <summary>
    /// Largest WRITE payload the filesystem will accept, in bytes. Defaults to 128 KiB.
    /// </summary>
    /// <remarks>
    /// This also sizes every request buffer, so it is a direct multiplier on resident memory: the
    /// pool can hold up to <see cref="MaxPooledRequests"/> buffers of <c>MaxWrite + 4096</c> bytes,
    /// every one of them past the Large Object Heap threshold. The default matches libfuse's and
    /// go-fuse's; a write-heavy filesystem should raise it, and nothing else should.
    /// <para>
    /// At the default, <see cref="FuseInitFlags.MaxPages"/> negotiates 32 pages — which is the same
    /// ceiling the kernel imposes without it. That capability starts paying only once this is
    /// raised above 128 KiB.
    /// </para>
    /// <para>
    /// The bound checked here is the ABI's. The running kernel's own ceiling is applied when a
    /// session is constructed, and lowers the advertised value rather than rejecting it.
    /// </para>
    /// </remarks>
    public uint MaxWrite
    {
        get => _maxWrite;
        set
        {
            var ceiling = AbiMaxWriteCeiling;
            if (value < FuseProtocol.MinReadBuffer || value > ceiling)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    $"MaxWrite must be between {FuseProtocol.MinReadBuffer} and {ceiling} bytes.");
            }

            _maxWrite = value;
        }
    }

    private static uint ReadKernelMaxWriteCeiling()
    {
        var pages = MaxPagesLimit;

        try
        {
            if (int.TryParse(File.ReadAllText("/proc/sys/fs/fuse/max_pages_limit").Trim(),
                    out var limit) && limit > 0)
            {
                pages = Math.Min(limit, MaxPagesLimit);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            // Older kernels do not publish the file at all, and a sandbox may hide it. The
            // pre-sysctl value is the right answer in both cases.
        }

        return (uint)(pages * Environment.SystemPageSize);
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

    private FuseInitFlags _capabilities =
        FuseInitFlags.AsyncRead
        | FuseInitFlags.BigWrites
        | FuseInitFlags.MaxPages
        | FuseInitFlags.ParallelDirOps
        | FuseInitFlags.AsyncDio;

    /// <summary>
    /// Capabilities to request during the handshake. What is actually enabled is the intersection
    /// of this and what the kernel offers.
    /// </summary>
    /// <remarks>
    /// The default set is deliberately conservative — it contains only capabilities this library
    /// fully implements. In particular <see cref="FuseInitFlags.DoReadDirPlus"/> is absent, so the
    /// kernel never sends READDIRPLUS and the plain READDIR path is always used.
    /// <para>
    /// Anything in <see cref="FuseProtocol.UnsupportedCapabilities"/> is refused here rather than
    /// negotiated, because the negotiated set is only ever echoed back to the kernel: a capability
    /// with nothing behind it changes what the kernel sends and then fails <i>silently</i>. A
    /// configuration mistake is worth a thrown exception; a filesystem that quietly creates
    /// unlabelled files, or whose every directory read answers ENOSYS, is not.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The value contains a capability this library cannot honour.
    /// </exception>
    public FuseInitFlags Capabilities
    {
        get => _capabilities;
        set
        {
            var refused = value & FuseProtocol.UnsupportedCapabilities;
            if (refused != FuseInitFlags.None)
            {
                // Nothing is applied when anything is refused. A partially applied set would leave
                // the caller believing they configured something they did not.
                throw new ArgumentException(
                    $"DeFUSE cannot honour these capabilities: {refused}. Negotiating them makes " +
                    "the kernel change the protocol in ways this library does not implement, and " +
                    "the failure would be silent. See FuseProtocol.UnsupportedCapabilities.",
                    nameof(value));
            }

            _capabilities = value;
        }
    }

    /// <summary>
    /// Upper bound on request buffers retained by the pool between requests. Defaults to 32.
    /// </summary>
    /// <remarks>
    /// Buffers beyond this are dropped for the GC rather than kept, so a burst of concurrent
    /// requests does not pin its peak footprint for the life of the process.
    /// </remarks>
    public int MaxPooledRequests { get; set; } = 32;
}
