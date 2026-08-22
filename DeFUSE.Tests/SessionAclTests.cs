using DeFUSE.Abi;
using DeFUSE.FileSystem;
using DeFUSE.Mount;

namespace DeFUSE.Tests;

/// <summary>
/// Tests for caller-identity filtering — the half of <c>allow_root</c> the kernel cannot do.
/// </summary>
/// <remarks>
/// The kernel is told <c>allow_other</c> for both <see cref="FuseSessionAcl.All"/> and
/// <see cref="FuseSessionAcl.RootAndOwner"/>, so from its side those two mounts are identical and open
/// to everyone. Everything that distinguishes them happens here.
/// </remarks>
public class SessionAclTests
{
    private const uint Owner = DispatcherHarness.DefaultUid;
    private const uint Stranger = 4321;
    private const uint Root = 0;

    /// <summary>Records whether the filesystem was reached at all.</summary>
    private sealed class ReachedFileSystem : FuseFileSystemBase
    {
        public List<ulong> Forgotten { get; } = [];

        public bool Reached { get; private set; }

        public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply)
        {
            Reached = true;
            reply.Ok(new FuseAttr { Ino = context.NodeId, Mode = StatMode.Directory | 0x1ED },
                TimeSpan.FromSeconds(1));
            return default;
        }

        public override ValueTask Read(FuseCallContext context, ReadRequest request, DataReply reply)
        {
            Reached = true;
            reply.Ok("data"u8);
            return default;
        }

        public override ValueTask ReadDir(FuseCallContext context, ReadDirRequest request,
            DirectoryReply reply)
        {
            Reached = true;
            reply.Ok();
            return default;
        }

        public override ValueTask Release(FuseCallContext context, ReleaseRequest request,
            EmptyReply reply)
        {
            Reached = true;
            reply.Ok();
            return default;
        }

        public override ValueTask ReleaseDir(FuseCallContext context, ReleaseRequest request,
            EmptyReply reply)
        {
            Reached = true;
            reply.Ok();
            return default;
        }

        public override void Forget(ulong nodeId, ulong lookupCount)
        {
            Reached = true;
            Forgotten.Add(nodeId);
        }
    }

    /* ---------- deriving the ACL from the mount ---------- */

    [Theory]
    [InlineData(FuseSessionAcl.Owner)]
    [InlineData(FuseSessionAcl.RootAndOwner, FuseMountOption.AllowRoot)]
    [InlineData(FuseSessionAcl.All, FuseMountOption.AllowOther)]
    [InlineData(FuseSessionAcl.All, FuseMountOption.AllowOther, FuseMountOption.AllowRoot)]
    public void MountOptionsDecideWhoIsServed(FuseSessionAcl expected, params FuseMountOption[] options)
    {
        var builder = FuseMountOptions.Create();
        foreach (var option in options)
        {
            builder.Add(option);
        }

        Assert.Equal(expected, builder.Build().Acl);
    }

    /// <summary>
    /// The mount's own answer and the one recovered from its arguments have to agree, or the raw
    /// <c>string[]</c> overload of <c>FuseMounter.Mount</c> would enforce something different from
    /// what the modelled options asked for.
    /// </summary>
    [Theory]
    [InlineData(FuseSessionAcl.Owner)]
    [InlineData(FuseSessionAcl.RootAndOwner, FuseMountOption.AllowRoot)]
    [InlineData(FuseSessionAcl.All, FuseMountOption.AllowOther)]
    [InlineData(FuseSessionAcl.All, FuseMountOption.AllowOther, FuseMountOption.AllowRoot)]
    public void TheAclSurvivesRendering(FuseSessionAcl expected, params FuseMountOption[] options)
    {
        var builder = FuseMountOptions.Create();
        foreach (var option in options)
        {
            builder.Add(option);
        }

        var rendered = builder.Build().ToArgumentArray();

        Assert.Equal(expected, FuseMountOptions.ResolveAcl(rendered));
    }

    /// <summary>Spellings <c>fuse_opt_parse</c> accepts that this library does not itself emit.</summary>
    [Theory]
    [InlineData(FuseSessionAcl.All, "-oallow_other")]
    [InlineData(FuseSessionAcl.All, "-o", "ro,allow_other,noatime")]
    [InlineData(FuseSessionAcl.RootAndOwner, "-o", "allow_root,default_permissions")]
    [InlineData(FuseSessionAcl.Owner, "-o", "fsname=allow_other")]
    [InlineData(FuseSessionAcl.Owner, "-o")]
    public void RawArgumentsAreUnderstoodToo(FuseSessionAcl expected, params string[] arguments) =>
        Assert.Equal(expected, FuseMountOptions.ResolveAcl(arguments));

    /* ---------- enforcement ---------- */

    [Fact]
    public void AForeignCallerIsRefusedUnderOwner()
    {
        var fs = new ReachedFileSystem();
        using var harness = new DispatcherHarness(fs, acl: FuseSessionAcl.Owner);

        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn(),
            uid: Stranger);

        Assert.Equal(Errno.EACCES, ReplyBytes.Errno(reply));
        Assert.False(fs.Reached);
    }

    [Fact]
    public void RootIsRefusedUnderOwner()
    {
        var fs = new ReachedFileSystem();
        using var harness = new DispatcherHarness(fs, acl: FuseSessionAcl.Owner);

        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn(),
            uid: Root);

        Assert.Equal(Errno.EACCES, ReplyBytes.Errno(reply));
        Assert.False(fs.Reached);
    }

    [Fact]
    public void TheOwnerIsServedUnderOwner()
    {
        var fs = new ReachedFileSystem();
        using var harness = new DispatcherHarness(fs, acl: FuseSessionAcl.Owner);

        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn(),
            uid: Owner);

        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.True(fs.Reached);
    }

    [Theory]
    [InlineData(Root, 0)]
    [InlineData(Owner, 0)]
    [InlineData(Stranger, Errno.EACCES)]
    public void RootAndOwnerAdmitsExactlyThoseTwo(uint uid, int expectedErrno)
    {
        using var harness = new DispatcherHarness(new ReachedFileSystem(),
            acl: FuseSessionAcl.RootAndOwner);

        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn(),
            uid: uid);

        Assert.Equal(expectedErrno, ReplyBytes.Errno(reply));
    }

    [Theory]
    [InlineData(Root)]
    [InlineData(Owner)]
    [InlineData(Stranger)]
    public void AllAdmitsEveryone(uint uid)
    {
        using var harness = new DispatcherHarness(new ReachedFileSystem(), acl: FuseSessionAcl.All);

        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn(),
            uid: uid);

        Assert.Equal(0, ReplyBytes.Errno(reply));
    }

    /* ---------- the allowlist ---------- */

    /// <summary>
    /// The kernel issues these on its own behalf, with no caller behind them, so the uid in the
    /// header decides nothing. Filtering them would break the mount for the owner as well.
    /// </summary>
    [Fact]
    public void ReadIsServedWhateverTheCallerLooksLike()
    {
        var fs = new ReachedFileSystem();
        using var harness = new DispatcherHarness(fs, acl: FuseSessionAcl.Owner);

        var reply = harness.Send(FuseOpCode.Read, 2,
            new FuseReadIn { Fh = 1, Size = 4 }, uid: Stranger);

        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.True(fs.Reached);
    }

    [Theory]
    [InlineData(FuseOpCode.Release)]
    [InlineData(FuseOpCode.ReleaseDir)]
    [InlineData(FuseOpCode.ReadDir)]
    public void TheRestOfTheAllowlistIsServedToo(FuseOpCode opCode)
    {
        var fs = new ReachedFileSystem();
        using var harness = new DispatcherHarness(fs, acl: FuseSessionAcl.Owner);

        // A FuseReadIn for all three: READDIR needs exactly that, and it is the longer struct, so
        // the two release opcodes decode their own shorter one out of its leading bytes.
        var reply = harness.Send(opCode, 2, new FuseReadIn { Fh = 1, Size = 64 }, uid: Stranger);

        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.True(fs.Reached);
    }

    /// <summary>
    /// FORGET is the one that must not be filtered. It takes no reply, so an EACCES for it would
    /// not even reach the kernel — the inode would simply keep its reference count for the life of
    /// the mount.
    /// </summary>
    [Fact]
    public void ForgetFromAForeignCallerStillReachesTheFilesystem()
    {
        var fs = new ReachedFileSystem();
        using var harness = new DispatcherHarness(fs, acl: FuseSessionAcl.Owner);

        var reply = harness.Send(FuseOpCode.Forget, 7, new FuseForgetIn { NLookup = 3 },
            uid: Stranger);

        Assert.Empty(reply);
        Assert.Equal([7ul], fs.Forgotten);
    }

    /// <summary>
    /// INIT arrives before anything is known about the caller, and is exempt for that reason. A
    /// mount whose handshake was refused would be unusable by its owner too.
    /// </summary>
    [Fact]
    public void TheHandshakeIsNeverFiltered()
    {
        using var harness = new DispatcherHarness(new ReachedFileSystem(), performHandshake: false,
            acl: FuseSessionAcl.Owner);

        var request = new FuseInitIn
        {
            Major = FuseProtocol.KernelVersion,
            Minor = FuseProtocol.KernelMinorVersion,
        };

        var reply = harness.Send(FuseOpCode.Init, 0, DispatcherHarness.Serialize(request),
            uid: Stranger);

        Assert.Equal(0, ReplyBytes.Errno(reply));
    }
}
