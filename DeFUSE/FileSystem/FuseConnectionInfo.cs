using DeFUSE.Abi;

namespace DeFUSE.FileSystem;

/// <summary>
/// The outcome of the INIT handshake, handed to <see cref="IFuseFileSystem.Init"/> before any
/// other operation runs.
/// </summary>
/// <remarks>
/// Read-only properties report what the kernel offered and what was agreed. The settable ones are
/// tuning knobs that are still open at that point: whatever they hold when
/// <see cref="IFuseFileSystem.Init"/> completes is what gets written into the INIT reply.
/// </remarks>
public sealed class FuseConnectionInfo
{
    internal FuseConnectionInfo(uint protocolMajor, uint protocolMinor,
        FuseInitFlags kernelCapabilities, FuseInitFlags enabledCapabilities, uint maxWrite)
    {
        ProtocolMajor = protocolMajor;
        ProtocolMinor = protocolMinor;
        KernelCapabilities = kernelCapabilities;
        EnabledCapabilities = enabledCapabilities;
        MaxWrite = maxWrite;
    }

    /// <summary>Negotiated protocol major version. Always 7.</summary>
    public uint ProtocolMajor { get; }

    /// <summary>Negotiated protocol minor version.</summary>
    public uint ProtocolMinor { get; }

    /// <summary>Everything the kernel said it can do.</summary>
    public FuseInitFlags KernelCapabilities { get; }

    /// <summary>
    /// What was actually agreed: the intersection of the kernel's offer and the library's request.
    /// </summary>
    /// <remarks>
    /// May be narrowed further here, but never widened — the kernel does not implement what it did
    /// not offer, and asking for it produces undefined behaviour rather than an error.
    /// </remarks>
    public FuseInitFlags EnabledCapabilities { get; set; }

    /// <summary>
    /// Largest WRITE payload the filesystem will accept, in bytes.
    /// </summary>
    /// <remarks>
    /// Fixed at negotiation time because the request buffers were already sized from it before the
    /// INIT request could be read.
    /// </remarks>
    public uint MaxWrite { get; }

    /// <summary>Readahead window the kernel should use, in bytes.</summary>
    public uint MaxReadAhead { get; set; }

    /// <summary>Maximum number of background requests the kernel may have outstanding.</summary>
    public ushort MaxBackground { get; set; }

    /// <summary>
    /// Number of outstanding background requests at which the kernel considers the filesystem
    /// congested. Zero leaves the kernel's own default in place.
    /// </summary>
    public ushort CongestionThreshold { get; set; }

    /// <summary>Timestamp granularity in nanoseconds. 1 means full nanosecond resolution.</summary>
    public uint TimeGranularity { get; set; } = 1;

    /// <summary>True when <paramref name="capability"/> was agreed by both sides.</summary>
    public bool IsEnabled(FuseInitFlags capability) =>
        (EnabledCapabilities & capability) == capability;
}
