using DeFUSE.Abi;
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

    [Fact]
    public void RejectsAnOlderProtocolMajor()
    {
        var outcome = FuseInitNegotiator.Negotiate(KernelOffer(major: 6), new FuseSessionOptions(),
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
        var outcome = FuseInitNegotiator.Negotiate(KernelOffer(major: 8), new FuseSessionOptions(),
            out var reply, out var replySize, out _);

        Assert.Equal(InitOutcome.VersionDowngrade, outcome);
        Assert.Equal(FuseProtocol.CompatInitOutSize, replySize);
        Assert.Equal(FuseProtocol.KernelVersion, reply.Major);
        Assert.Equal(FuseProtocol.KernelMinorVersion, reply.Minor);
    }

    [Fact]
    public void RejectsAProtocolMinorBelowTheSupportedFloor()
    {
        var outcome = FuseInitNegotiator.Negotiate(
            KernelOffer(minor: FuseProtocol.MinimumKernelMinorVersion - 1),
            new FuseSessionOptions(), out _, out _, out _);

        Assert.Equal(InitOutcome.Unsupported, outcome);
    }

    [Fact]
    public void NegotiatesDownToTheKernelsMinorVersion()
    {
        var outcome = FuseInitNegotiator.Negotiate(KernelOffer(minor: 31), new FuseSessionOptions(),
            out _, out _, out var connection);

        Assert.Equal(InitOutcome.Established, outcome);
        Assert.Equal(31u, connection!.ProtocolMinor);
    }

    [Fact]
    public void NeverNegotiatesAboveItsOwnMinorVersion()
    {
        var outcome = FuseInitNegotiator.Negotiate(KernelOffer(minor: 99), new FuseSessionOptions(),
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
                           FuseInitFlags.DoReadDirPlus,
        };

        // The kernel offers AsyncRead and ParallelDirOps, but not MaxPages or DoReadDirPlus.
        var offer = KernelOffer(flags: FuseInitFlags.AsyncRead | FuseInitFlags.ParallelDirOps);

        FuseInitNegotiator.Negotiate(offer, options, out _, out _, out var connection);

        Assert.True(connection!.IsEnabled(FuseInitFlags.AsyncRead));
        Assert.False(connection.IsEnabled(FuseInitFlags.MaxPages));      // we wanted it, kernel did not offer
        Assert.False(connection.IsEnabled(FuseInitFlags.DoReadDirPlus)); // likewise
        Assert.False(connection.IsEnabled(FuseInitFlags.ParallelDirOps)); // kernel offered, we did not ask
    }

    /// <summary>
    /// <c>flags2</c> is only meaningful once the kernel announces the extended INIT; before that it
    /// is a reserved word and reading it would invent capabilities out of padding.
    /// </summary>
    [Fact]
    public void IgnoresTheHighFlagWordWhenTheKernelDidNotAnnounceInitExt()
    {
        var options = new FuseSessionOptions { Capabilities = FuseInitFlags.SecurityCtx };

        var offer = KernelOffer();
        offer.Flags = 0;                                    // no InitExt
        offer.Flags2 = (uint)(FuseInitFlags.SecurityCtx.High()); // garbage as far as we are concerned

        FuseInitNegotiator.Negotiate(offer, options, out _, out _, out var connection);

        Assert.False(connection!.IsEnabled(FuseInitFlags.SecurityCtx));
    }

    [Fact]
    public void SetsInitExtWheneverAHighCapabilityIsEnabled()
    {
        var options = new FuseSessionOptions
        {
            Capabilities = FuseInitFlags.InitExt | FuseInitFlags.SecurityCtx,
        };

        var offer = KernelOffer(flags: FuseInitFlags.InitExt | FuseInitFlags.SecurityCtx);

        FuseInitNegotiator.Negotiate(offer, options, out _, out _, out var connection);

        Assert.True(connection!.IsEnabled(FuseInitFlags.SecurityCtx));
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

        FuseInitNegotiator.Negotiate(offer, options, out _, out _, out var connection);

        var expected = (uint)(FuseSessionOptions.DefaultPagesPerRequest * Environment.SystemPageSize);
        Assert.Equal(expected, connection!.MaxWrite);
    }

    [Fact]
    public void KeepsMaxWriteWhenMaxPagesWasNegotiated()
    {
        var options = new FuseSessionOptions { MaxWrite = 1024 * 1024 };
        var offer = KernelOffer(flags: FuseInitFlags.MaxPages);

        FuseInitNegotiator.Negotiate(offer, options, out _, out _, out var connection);

        Assert.Equal(1024u * 1024u, connection!.MaxWrite);

        var reply = FuseInitNegotiator.BuildReply(connection);
        Assert.Equal((ushort)(1024 * 1024 / Environment.SystemPageSize), reply.MaxPages);
    }

    [Fact]
    public void LeavesMaxPagesZeroWhenTheCapabilityWasNotNegotiated()
    {
        var offer = KernelOffer(flags: FuseInitFlags.AsyncRead);

        FuseInitNegotiator.Negotiate(offer, new FuseSessionOptions(), out _, out _, out var connection);

        Assert.Equal((ushort)0, FuseInitNegotiator.BuildReply(connection!).MaxPages);
    }

    /// <summary>Readahead is the smaller of what we want and what the kernel offered.</summary>
    [Fact]
    public void TakesTheSmallerReadaheadWindow()
    {
        var options = new FuseSessionOptions { MaxReadAhead = 512 * 1024 };
        var offer = KernelOffer(maxReadAhead: 64 * 1024);

        FuseInitNegotiator.Negotiate(offer, options, out _, out _, out var connection);

        Assert.Equal(64u * 1024u, connection!.MaxReadAhead);
    }

    /// <summary>
    /// Older kernels know a shorter <c>fuse_init_out</c> and reject a reply longer than the one
    /// they expect.
    /// </summary>
    [Theory]
    [InlineData(11u, 24)] // < 7.23 -> FUSE_COMPAT_22_INIT_OUT_SIZE
    [InlineData(22u, 24)]
    [InlineData(23u, 64)] // >= 7.23 -> the full struct
    [InlineData(45u, 64)]
    public void UsesTheReplySizeTheKernelUnderstands(uint kernelMinor, int expectedSize)
    {
        FuseInitNegotiator.Negotiate(KernelOffer(minor: kernelMinor), new FuseSessionOptions(),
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

        FuseInitNegotiator.Negotiate(KernelOffer(flags: FuseInitFlags.MaxPages), options,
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
