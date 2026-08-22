using DeFUSE.Abi;
using DeFUSE.Mount;
using DeFUSE.Session;

namespace DeFUSE.Tests;

/// <summary>
/// Tests for what a session may be configured to do, and what it costs when nobody configures it.
/// </summary>
public class SessionOptionsTests
{
    /* ---------- capabilities the library cannot honour ---------- */

    public static TheoryData<FuseInitFlags> UnsupportedCapabilities()
    {
        var data = new TheoryData<FuseInitFlags>();

        foreach (var capability in Enum.GetValues<FuseInitFlags>())
        {
            if (capability != FuseInitFlags.None &&
                (FuseProtocol.UnsupportedCapabilities & capability) == capability)
            {
                data.Add(capability);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnsupportedCapabilities))]
    public void EveryUnsupportedCapabilityIsRefused(FuseInitFlags capability)
    {
        var options = new FuseSessionOptions();

        var thrown = Assert.Throws<ArgumentException>(() => options.Capabilities |= capability);

        // The message has to name the bit, or a caller enabling several at once cannot tell which
        // of them was the problem.
        Assert.Contains(capability.ToString(), thrown.Message);
    }

    /// <summary>
    /// Nothing is applied when anything is refused. A partly applied set would leave the caller
    /// believing they configured something they did not.
    /// </summary>
    [Fact]
    public void RefusingIsAllOrNothing()
    {
        var options = new FuseSessionOptions();
        var before = options.Capabilities;

        Assert.Throws<ArgumentException>(() =>
            options.Capabilities = FuseInitFlags.AsyncRead | FuseInitFlags.DoReadDirPlus);

        Assert.Equal(before, options.Capabilities);
    }

    /// <summary>
    /// The refused set and the default requested set must stay disjoint. Refusing a capability the
    /// library goes on to ask for by default would make every session throw on construction, and
    /// the two lists are edited at different times for different reasons.
    /// </summary>
    [Fact]
    public void TheDefaultSetRequestsNothingUnsupported() =>
        Assert.Equal(FuseInitFlags.None,
            new FuseSessionOptions().Capabilities & FuseProtocol.UnsupportedCapabilities);

    [Fact]
    public void ACapabilityTheLibraryImplementsIsStillAccepted()
    {
        var options = new FuseSessionOptions { Capabilities = FuseInitFlags.AtomicOTrunc };

        Assert.Equal(FuseInitFlags.AtomicOTrunc, options.Capabilities);
    }

    /// <summary>
    /// READDIRPLUS is the one most likely to be reached for by mistake: in a list of flags it reads
    /// as free performance, and enabling it would make every directory read answer ENOSYS.
    /// </summary>
    [Fact]
    public void ReadDirPlusIsAmongTheRefused() =>
        Assert.Equal(FuseInitFlags.DoReadDirPlus,
            FuseProtocol.UnsupportedCapabilities & FuseInitFlags.DoReadDirPlus);

    /* ---------- memory ---------- */

    [Fact]
    public void TheDefaultMaxWriteIsOneHundredAndTwentyEightKiB() =>
        Assert.Equal(128u * 1024u, new FuseSessionOptions().MaxWrite);

    [Fact]
    public void MaxWriteAboveTheAbiCeilingIsRejected()
    {
        var options = new FuseSessionOptions();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            options.MaxWrite = FuseSessionOptions.AbiMaxWriteCeiling + 1);
    }

    [Fact]
    public void MaxWriteBelowTheKernelsMinimumReadBufferIsRejected()
    {
        var options = new FuseSessionOptions();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            options.MaxWrite = FuseProtocol.MinReadBuffer - 1);
    }

    /// <summary>
    /// The running kernel's ceiling lowers what a session advertises; it does not make the value
    /// illegal. A sysctl an administrator can change must not decide whether a program compiles
    /// and runs correctly on one machine and throws on another.
    /// </summary>
    [Fact]
    public void TheKernelCeilingClampsRatherThanRejects()
    {
        var options = new FuseSessionOptions { MaxWrite = FuseSessionOptions.AbiMaxWriteCeiling };

        var settings = SessionSettings.Resolve(options, FuseSessionAcl.Owner, logger: null);

        Assert.Equal(FuseSessionOptions.AbiMaxWriteCeiling, options.MaxWrite);
        Assert.Equal(Math.Min(options.MaxWrite, FuseSessionOptions.KernelMaxWriteCeiling),
            settings.MaxWrite);
    }

    [Fact]
    public void TheKernelCeilingIsNeverAboveTheAbiCeiling() =>
        Assert.True(FuseSessionOptions.KernelMaxWriteCeiling <=
                    FuseSessionOptions.AbiMaxWriteCeiling);

    [Fact]
    public void ARequestBufferHoldsAMaximumWritePlusItsHeaders()
    {
        var settings = SessionSettings.Resolve(new FuseSessionOptions(), FuseSessionAcl.Owner,
            logger: null);

        Assert.Equal((int)settings.MaxWrite + FuseProtocol.BufferHeaderSize,
            settings.RequestBufferSize);
    }

    /* ---------- the scope pool ---------- */

    [Fact]
    public void ThePoolRetainsAtMostItsCapUnderABurst()
    {
        const int Cap = 4;
        var pool = new RequestScopePool(FuseProtocol.MinReadBuffer, Cap);

        var burst = Enumerable.Range(0, Cap * 8).Select(_ => pool.Rent()).ToArray();
        foreach (var scope in burst)
        {
            pool.Return(scope);
        }

        Assert.Equal(Cap, pool.Retained);
    }

    [Fact]
    public void ClearingThePoolReturnsTheRetainedCountToZero()
    {
        var pool = new RequestScopePool(FuseProtocol.MinReadBuffer, maxRetained: 4);

        // Rented all at once, so four distinct scopes exist before any of them goes back.
        var scopes = Enumerable.Range(0, 4).Select(_ => pool.Rent()).ToArray();
        foreach (var scope in scopes)
        {
            pool.Return(scope);
        }

        Assert.Equal(4, pool.Retained);

        pool.Clear();

        Assert.Equal(0, pool.Retained);

        // Still usable afterwards: Clear drops what was held, it does not close the pool.
        pool.Return(pool.Rent());
        Assert.Equal(1, pool.Retained);
    }
}
