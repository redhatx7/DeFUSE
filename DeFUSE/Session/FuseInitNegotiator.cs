using System.Runtime.CompilerServices;
using DeFUSE.Abi;
using DeFUSE.FileSystem;

namespace DeFUSE.Session;

/// <summary>What the caller should do with the result of a negotiation attempt.</summary>
internal enum InitOutcome
{
    /// <summary>Handshake complete. Send the reply and start serving requests.</summary>
    Established,

    /// <summary>
    /// The kernel speaks a newer major version. Send the version-only reply; the kernel will
    /// downgrade and send a second INIT.
    /// </summary>
    VersionDowngrade,

    /// <summary>The kernel's protocol version cannot be supported. Fail the request.</summary>
    Unsupported,
}

/// <summary>
/// Implements the FUSE_INIT handshake.
/// </summary>
/// <remarks>
/// This is owned by the library rather than exposed to filesystem code: nothing else works until
/// version and capabilities are agreed, and getting it wrong leaves the mount hung rather than
/// producing a diagnosable error.
/// </remarks>
internal static class FuseInitNegotiator
{
    /// <summary>
    /// Negotiates against the kernel's INIT request.
    /// </summary>
    /// <param name="request">The kernel's offer.</param>
    /// <param name="options">What this session wants.</param>
    /// <param name="maxWrite">
    /// The write size to advertise. Taken separately from <paramref name="options"/> because it is
    /// the resolved value — already lowered to this kernel's ceiling, and already the size the
    /// request buffers were allocated at.
    /// </param>
    /// <param name="reply">The reply to send, valid unless the outcome is <see cref="InitOutcome.Unsupported"/>.</param>
    /// <param name="replySize">
    /// How many bytes of <paramref name="reply"/> to send. Older kernels know a shorter struct and
    /// reject a reply longer than the one they expect.
    /// </param>
    /// <param name="connection">The negotiated parameters, on success.</param>
    public static InitOutcome Negotiate(
        in FuseInitIn request,
        FuseSessionOptions options,
        uint maxWrite,
        out FuseInitOut reply,
        out int replySize,
        out FuseConnectionInfo? connection)
    {
        reply = default;
        connection = null;

        if (request.Major < FuseProtocol.KernelVersion)
        {
            // Protocol 6 and older are a different wire format entirely, not a subset.
            replySize = 0;
            return InitOutcome.Unsupported;
        }

        if (request.Major > FuseProtocol.KernelVersion)
        {
            // Announce our version and stop there. The kernel reads just these two fields, lowers
            // itself to our major, and sends a fresh INIT — so nothing else is worth filling in.
            reply = new FuseInitOut
            {
                Major = FuseProtocol.KernelVersion,
                Minor = FuseProtocol.KernelMinorVersion,
            };
            replySize = FuseProtocol.CompatInitOutSize;
            return InitOutcome.VersionDowngrade;
        }

        if (request.Minor < FuseProtocol.MinimumKernelMinorVersion)
        {
            replySize = 0;
            return InitOutcome.Unsupported;
        }

        var minor = Math.Min(request.Minor, FuseProtocol.KernelMinorVersion);

        // flags2 only carries meaning when the kernel announced the extended INIT; before that it
        // is one of the reserved words and reading it would invent capabilities out of padding.
        var kernelCapabilities = (request.Flags & (uint)FuseInitFlags.InitExt) != 0
            ? FuseInitFlagsExtensions.Combine(request.Flags, request.Flags2)
            : (FuseInitFlags)request.Flags;

        var enabled = kernelCapabilities & options.Capabilities;

        // Anything above bit 31 travels in flags2, which the kernel only reads if InitExt is set.
        if ((ulong)enabled > uint.MaxValue)
        {
            enabled |= FuseInitFlags.InitExt;
        }

        connection = new FuseConnectionInfo(FuseProtocol.KernelVersion, minor, kernelCapabilities,
            enabled, ClampMaxWrite(maxWrite, enabled))
        {
            MaxReadAhead = Math.Min(options.MaxReadAhead, request.MaxReadAhead),
            MaxBackground = options.MaxBackground,
            CongestionThreshold = options.CongestionThreshold,
            TimeGranularity = options.TimeGranularity,
        };

        replySize = ReplySizeFor(request.Minor);
        return InitOutcome.Established;
    }

    /// <summary>
    /// Builds the INIT reply from the negotiated connection, after the filesystem has had its
    /// chance to adjust it.
    /// </summary>
    public static FuseInitOut BuildReply(FuseConnectionInfo connection)
    {
        var pageSize = (uint)Environment.SystemPageSize;

        return new FuseInitOut
        {
            Major = connection.ProtocolMajor,
            Minor = connection.ProtocolMinor,
            MaxReadAhead = connection.MaxReadAhead,
            Flags = connection.EnabledCapabilities.Low(),
            Flags2 = connection.EnabledCapabilities.High(),
            MaxBackground = connection.MaxBackground,
            CongestionThreshold = connection.CongestionThreshold,
            MaxWrite = connection.MaxWrite,
            TimeGran = connection.TimeGranularity,

            // Only read by the kernel when MaxPages was agreed; harmless otherwise.
            MaxPages = connection.IsEnabled(FuseInitFlags.MaxPages)
                ? (ushort)((connection.MaxWrite + pageSize - 1) / pageSize)
                : (ushort)0,
        };
    }

    /// <summary>
    /// Reduces the advertised write size to what the negotiated capabilities actually permit.
    /// </summary>
    private static uint ClampMaxWrite(uint requested, FuseInitFlags enabled)
    {
        var pageSize = (uint)Environment.SystemPageSize;

        // Without MaxPages the kernel caps a request at FUSE_DEFAULT_MAX_PAGES_PER_REQ pages
        // regardless of what max_write claims, so advertising more would promise a size the kernel
        // will never send and can never accept.
        var ceiling = (enabled & FuseInitFlags.MaxPages) != 0
            ? (uint)(FuseSessionOptions.MaxPagesLimit * pageSize)
            : (uint)(FuseSessionOptions.DefaultPagesPerRequest * pageSize);

        return Math.Min(requested, ceiling);
    }

    /// <summary>
    /// How many bytes of <see cref="FuseInitOut"/> the kernel at <paramref name="kernelMinor"/>
    /// knows how to read.
    /// </summary>
    private static int ReplySizeFor(uint kernelMinor) => kernelMinor switch
    {
        < 5 => FuseProtocol.CompatInitOutSize,
        < 23 => FuseProtocol.Compat22InitOutSize,
        _ => Unsafe.SizeOf<FuseInitOut>(),
    };
}
