using DeFUSE.Abi;
using DeFUSE.FileSystem;
using DeFUSE.Session;

namespace DeFUSE.Tests;

/// <summary>
/// Tests for the INIT handshake — the exchange that has to succeed before any other operation
/// works at all.
/// </summary>
public class InitNegotiatorTests
{
    private static FuseInitIn KernelOffer(
        uint major = FuseProtocol.KernelVersion,
        uint minor = FuseProtocol.KernelMinorVersion,
        FuseInitFlags flags = FuseInitFlags.None,
        uint maxReadAhead = 1024 * 1024) => new()
    {
        Major = major,
        Minor = minor,
        MaxReadAhead = maxReadAhead,
        Flags = flags.Low(),
        Flags2 = flags.High(),
    };

    /// <summary>
    /// Negotiates with the write size taken straight from the options.
    /// </summary>
    /// <remarks>
    /// A live session passes the <i>resolved</i> size, which may have been lowered to the running
    /// kernel's ceiling. These tests are about the negotiation itself, so they hand over what was
    /// asked for and leave that clamping to <c>SessionSettings</c>.
    /// </remarks>
    private static InitOutcome Negotiate(in FuseInitIn request, FuseSessionOptions options,
        out FuseInitOut reply, out int replySize, out FuseConnectionInfo? connection) =>
        FuseInitNegotiator.Negotiate(request, options, options.MaxWrite, out reply, out replySize,
            out connection);

    [Fact]
    public void RejectsAnOlderProtocolMajor()
    {
        var outcome = Negotiate(KernelOffer(major: 6), new FuseSessionOptions(),
            out _, out _, out var connection);

        Assert.Equal(InitOutcome.Unsupported, outcome);
        Assert.Null(connection);
    }

    /// <summary>
    /// A newer kernel gets our version back in a minimal reply, and then re-sends INIT at the
    /// lower version.
    /// </summary>
    [Fact]
    public void AnswersANewerKernelWithAVersionOnlyReply()
    {
        var outcome = Negotiate(KernelOffer(major: 8), new FuseSessionOptions(),
            out var reply, out var replySize, out _);

        Assert.Equal(InitOutcome.VersionDowngrade, outcome);
        Assert.Equal(FuseProtocol.CompatInitOutSize, replySize);
        Assert.Equal(FuseProtocol.KernelVersion, reply.Major);
        Assert.Equal(FuseProtocol.KernelMinorVersion, reply.Minor);
    }

    [Fact]
    public void RejectsAProtocolMinorBelowTheSupportedFloor()
    {
        var outcome = Negotiate(
            KernelOffer(minor: FuseProtocol.MinimumKernelMinorVersion - 1),
            new FuseSessionOptions(), out _, out _, out _);

        Assert.Equal(InitOutcome.Unsupported, outcome);
    }

    [Fact]
    public void NegotiatesDownToTheKernelsMinorVersion()
    {
        var outcome = Negotiate(KernelOffer(minor: 31), new FuseSessionOptions(),
            out _, out _, out var connection);

        Assert.Equal(InitOutcome.Established, outcome);
        Assert.Equal(31u, connection!.ProtocolMinor);
    }

    [Fact]
    public void NeverNegotiatesAboveItsOwnMinorVersion()
    {
        var outcome = Negotiate(KernelOffer(minor: 99), new FuseSessionOptions(),
            out _, out _, out var connection);

        Assert.Equal(InitOutcome.Established, outcome);
        Assert.Equal(FuseProtocol.KernelMinorVersion, connection!.ProtocolMinor);
    }

    /// <summary>Capabilities are the intersection: never something only one side offered.</summary>
    [Fact]
    public void EnablesOnlyCapabilitiesBothSidesOffered()
    {
        var options = new FuseSessionOptions
        {
            Capabilities = FuseInitFlags.AsyncRead | FuseInitFlags.MaxPages |
                           FuseInitFlags.AsyncDio,
        };

        // The kernel offers AsyncRead and ParallelDirOps, but not MaxPages or AsyncDio.
        var offer = KernelOffer(flags: FuseInitFlags.AsyncRead | FuseInitFlags.ParallelDirOps);

        Negotiate(offer, options, out _, out _, out var connection);

        Assert.True(connection!.IsEnabled(FuseInitFlags.AsyncRead));
        Assert.False(connection.IsEnabled(FuseInitFlags.MaxPages));   // we wanted it, kernel did not offer
        Assert.False(connection.IsEnabled(FuseInitFlags.AsyncDio));   // likewise
        Assert.False(connection.IsEnabled(FuseInitFlags.ParallelDirOps)); // kernel offered, we did not ask
    }

    /// <summary>
    /// Any capability above bit 31, which is what makes these two tests about the flag-word split
    /// rather than about the capability itself.
    /// </summary>
    private const FuseInitFlags HighCapability = FuseInitFlags.HasExpireOnly;

    /// <summary>
    /// <c>flags2</c> is only meaningful once the kernel announces the extended INIT; before that it
    /// is a reserved word and reading it would invent capabilities out of padding.
    /// </summary>
    [Fact]
    public void IgnoresTheHighFlagWordWhenTheKernelDidNotAnnounceInitExt()
    {
        var options = new FuseSessionOptions { Capabilities = HighCapability };

        var offer = KernelOffer();
        offer.Flags = 0;                                // no InitExt
        offer.Flags2 = HighCapability.High();           // garbage as far as we are concerned

        Negotiate(offer, options, out _, out _, out var connection);

        Assert.False(connection!.IsEnabled(HighCapability));
    }

    [Fact]
    public void SetsInitExtWheneverAHighCapabilityIsEnabled()
    {
        var options = new FuseSessionOptions
        {
            Capabilities = FuseInitFlags.InitExt | HighCapability,
        };

        var offer = KernelOffer(flags: FuseInitFlags.InitExt | HighCapability);

        Negotiate(offer, options, out _, out _, out var connection);

        Assert.True(connection!.IsEnabled(HighCapability));
        Assert.True(connection.IsEnabled(FuseInitFlags.InitExt));

        var reply = FuseInitNegotiator.BuildReply(connection);
        Assert.NotEqual(0u, reply.Flags2);
    }

    /// <summary>
    /// Without <c>FUSE_MAX_PAGES</c> the kernel caps a request at 32 pages regardless of what
    /// <c>max_write</c> claims, so advertising more would promise a size it will never send.
    /// </summary>
    [Fact]
    public void ClampsMaxWriteWhenMaxPagesWasNotNegotiated()
    {
        var options = new FuseSessionOptions { MaxWrite = 1024 * 1024 };
        var offer = KernelOffer(flags: FuseInitFlags.AsyncRead); // no MaxPages

        Negotiate(offer, options, out _, out _, out var connection);

        var expected = (uint)(FuseSessionOptions.DefaultPagesPerRequest * Environment.SystemPageSize);
        Assert.Equal(expected, connection!.MaxWrite);
    }

    [Fact]
    public void KeepsMaxWriteWhenMaxPagesWasNegotiated()
    {
        var options = new FuseSessionOptions { MaxWrite = 1024 * 1024 };
        var offer = KernelOffer(flags: FuseInitFlags.MaxPages);

        Negotiate(offer, options, out _, out _, out var connection);

        Assert.Equal(1024u * 1024u, connection!.MaxWrite);

        var reply = FuseInitNegotiator.BuildReply(connection);
        Assert.Equal((ushort)(1024 * 1024 / Environment.SystemPageSize), reply.MaxPages);
    }

    [Fact]
    public void LeavesMaxPagesZeroWhenTheCapabilityWasNotNegotiated()
    {
        var offer = KernelOffer(flags: FuseInitFlags.AsyncRead);

        Negotiate(offer, new FuseSessionOptions(), out _, out _, out var connection);

        Assert.Equal((ushort)0, FuseInitNegotiator.BuildReply(connection!).MaxPages);
    }

    /// <summary>Readahead is the smaller of what we want and what the kernel offered.</summary>
    [Fact]
    public void TakesTheSmallerReadaheadWindow()
    {
        var options = new FuseSessionOptions { MaxReadAhead = 512 * 1024 };
        var offer = KernelOffer(maxReadAhead: 64 * 1024);

        Negotiate(offer, options, out _, out _, out var connection);

        Assert.Equal(64u * 1024u, connection!.MaxReadAhead);
    }

    /// <summary>
    /// Older kernels know a shorter <c>fuse_init_out</c> and reject a reply longer than the one
    /// they expect.
    /// </summary>
    [Theory]
    [InlineData(12u, 24)] // the oldest minor negotiated at all; < 7.23 -> FUSE_COMPAT_22_INIT_OUT_SIZE
    [InlineData(22u, 24)]
    [InlineData(23u, 64)] // >= 7.23 -> the full struct
    [InlineData(45u, 64)]
    public void UsesTheReplySizeTheKernelUnderstands(uint kernelMinor, int expectedSize)
    {
        Negotiate(KernelOffer(minor: kernelMinor), new FuseSessionOptions(),
            out _, out var replySize, out _);

        Assert.Equal(expectedSize, replySize);
    }

    [Fact]
    public void BuildsAReplyThatEchoesTheNegotiatedValues()
    {
        var options = new FuseSessionOptions
        {
            MaxBackground = 24,
            CongestionThreshold = 18,
            TimeGranularity = 1000,
        };

        Negotiate(KernelOffer(flags: FuseInitFlags.MaxPages), options,
            out _, out _, out var connection);

        var reply = FuseInitNegotiator.BuildReply(connection!);

        Assert.Equal(FuseProtocol.KernelVersion, reply.Major);
        Assert.Equal(FuseProtocol.KernelMinorVersion, reply.Minor);
        Assert.Equal((ushort)24, reply.MaxBackground);
        Assert.Equal((ushort)18, reply.CongestionThreshold);
        Assert.Equal(1000u, reply.TimeGran);
        Assert.Equal(connection!.MaxWrite, reply.MaxWrite);
    }

    /// <summary>
    /// READDIRPLUS is never negotiated by default, because the dispatcher does not implement it.
    /// Asking for a capability the library cannot serve leaves the kernel sending requests that
    /// only ever fail.
    /// </summary>
    [Fact]
    public void DoesNotRequestReadDirPlusByDefault()
    {
        var options = new FuseSessionOptions();
        Assert.False(options.Capabilities.HasFlag(FuseInitFlags.DoReadDirPlus));
    }
}
