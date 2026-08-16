using DeFUSE.Abi;
using DeFUSE.FileSystem;
using DeFUSE.Session;

namespace DeFUSE.Tests;

/// <summary>
/// End-to-end tests for request routing: real request bytes in, real reply bytes out.
/// </summary>
public class DispatcherTests
{
    /// <summary>A filesystem that records what it was asked and answers plausibly.</summary>
    private sealed class RecordingFileSystem : FuseFileSystemBase
    {
        public List<(ulong NodeId, ulong Count)> Forgotten { get; } = [];
        public List<string> Looked { get; } = [];
        public FuseCallContext LastContext { get; private set; }
        public bool Initialised { get; private set; }
        public bool WasDestroyed { get; private set; }

        public override ValueTask Init(FuseConnectionInfo connection)
        {
            Initialised = true;
            return default;
        }

        public override ValueTask Destroy()
        {
            WasDestroyed = true;
            return default;
        }

        public override ValueTask Lookup(FuseCallContext context, ReadOnlyMemory<byte> name,
            EntryReply reply)
        {
            LastContext = context;
            Looked.Add(System.Text.Encoding.UTF8.GetString(name.Span));
            reply.Ok(2, 1, new FuseAttr { Ino = 2, Mode = StatMode.RegularFile | 0x1A4 },
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            return default;
        }

        public override void Forget(ulong nodeId, ulong lookupCount) =>
            Forgotten.Add((nodeId, lookupCount));

        public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply)
        {
            LastContext = context;
            reply.Ok(new FuseAttr { Ino = context.NodeId, Mode = StatMode.Directory | 0x1ED },
                TimeSpan.FromSeconds(2));
            return default;
        }
    }

    /* ---------- the handshake ---------- */

    [Fact]
    public void InitHandshakeProducesAValidReply()
    {
        var fs = new RecordingFileSystem();
        using var harness = new DispatcherHarness(fs, performHandshake: false);

        var reply = harness.Handshake();

        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.Equal((uint)(ReplyBytes.HeaderSize + 64), ReplyBytes.Length(reply));

        var init = ReplyBytes.PayloadAs<FuseInitOut>(reply);
        Assert.Equal(FuseProtocol.KernelVersion, init.Major);
        Assert.Equal(FuseProtocol.KernelMinorVersion, init.Minor);
        Assert.True(init.MaxWrite > 0);
        Assert.True(fs.Initialised);
    }

    [Fact]
    public void RequestsBeforeTheHandshakeAreRefused()
    {
        using var harness = new DispatcherHarness(new RecordingFileSystem(), performHandshake: false);

        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId,
            new FuseGetAttrIn());

        Assert.Equal(Errno.EIO, ReplyBytes.Errno(reply));
    }

    [Fact]
    public void UnsupportedKernelMajorIsRejectedWithEProto()
    {
        using var harness = new DispatcherHarness(new RecordingFileSystem(), performHandshake: false);

        var reply = harness.Send(FuseOpCode.Init, 0, new FuseInitIn { Major = 6, Minor = 0 });

        Assert.Equal(Errno.EPROTO, ReplyBytes.Errno(reply));
    }

    /* ---------- routing ---------- */

    [Fact]
    public void LookupReceivesTheNameWithoutItsTerminator()
    {
        var fs = new RecordingFileSystem();
        using var harness = new DispatcherHarness(fs);

        var reply = harness.Send(FuseOpCode.Lookup, FuseProtocol.RootId,
            DispatcherHarness.NameBytes("hello.txt"));

        Assert.Equal(["hello.txt"], fs.Looked);
        Assert.Equal(0, ReplyBytes.Errno(reply));

        var entry = ReplyBytes.PayloadAs<FuseEntryOut>(reply);
        Assert.Equal(2ul, entry.NodeId);
        Assert.Equal(1ul, entry.EntryValid);
    }

    [Fact]
    public void CallerIdentityReachesTheHandler()
    {
        var fs = new RecordingFileSystem();
        using var harness = new DispatcherHarness(fs);

        harness.Send(FuseOpCode.GetAttr, nodeId: 7, new FuseGetAttrIn());

        Assert.Equal(7ul, fs.LastContext.NodeId);
        Assert.Equal(1000u, fs.LastContext.Uid);
        Assert.Equal(1000u, fs.LastContext.Gid);
        Assert.Equal(4242u, fs.LastContext.Pid);
    }

    [Fact]
    public void ReplyCarriesTheUniqueOfItsRequest()
    {
        using var harness = new DispatcherHarness(new RecordingFileSystem());

        var expected = harness.NextUnique;
        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn());

        Assert.Equal(expected, ReplyBytes.Unique(reply));
    }

    [Fact]
    public void UnhandledOpcodesAnswerEnoSys()
    {
        using var harness = new DispatcherHarness(new RecordingFileSystem());

        var reply = harness.Send(FuseOpCode.SetAttr, FuseProtocol.RootId, new FuseSetAttrIn());

        Assert.Equal(Errno.ENOSYS, ReplyBytes.Errno(reply));
    }

    /// <summary>
    /// Answering INTERRUPT with ENOSYS is what tells the kernel this filesystem cannot act on
    /// interrupts, after which it stops sending them.
    /// </summary>
    [Fact]
    public void InterruptAnswersEnoSys()
    {
        using var harness = new DispatcherHarness(new RecordingFileSystem());

        var reply = harness.Send(FuseOpCode.Interrupt, 0, new FuseInterruptIn { Unique = 3 });

        Assert.Equal(Errno.ENOSYS, ReplyBytes.Errno(reply));
    }

    [Fact]
    public void DestroyIsAcknowledgedAndStopsTheSession()
    {
        var fs = new RecordingFileSystem();
        using var harness = new DispatcherHarness(fs);

        var reply = harness.Send(FuseOpCode.Destroy, 0, ReadOnlySpan<byte>.Empty);

        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.True(fs.WasDestroyed);
        Assert.True(harness.Destroyed);
    }

    /* ---------- the operations that must never be answered ---------- */

    /// <summary>
    /// FORGET carries no reply. Writing one would put a <c>unique</c> on the wire that the kernel
    /// has already retired, where it can be matched against an unrelated request.
    /// </summary>
    [Fact]
    public void ForgetProducesNoReplyAtAll()
    {
        var fs = new RecordingFileSystem();
        using var harness = new DispatcherHarness(fs);

        var reply = harness.Send(FuseOpCode.Forget, nodeId: 9, new FuseForgetIn { NLookup = 3 });

        Assert.Empty(reply);
        Assert.Equal([(9ul, 3ul)], fs.Forgotten);
    }

    [Fact]
    public void BatchForgetProducesNoReplyAndForgetsEveryEntry()
    {
        var fs = new RecordingFileSystem();
        using var harness = new DispatcherHarness(fs);

        var payload = new List<byte>();
        payload.AddRange(DispatcherHarness.Serialize(new FuseBatchForgetIn { Count = 2 }));
        payload.AddRange(DispatcherHarness.Serialize(new FuseForgetOne { NodeId = 4, NLookup = 1 }));
        payload.AddRange(DispatcherHarness.Serialize(new FuseForgetOne { NodeId = 5, NLookup = 2 }));

        var reply = harness.Send(FuseOpCode.BatchForget, 0, payload.ToArray());

        Assert.Empty(reply);
        Assert.Equal([(4ul, 1ul), (5ul, 2ul)], fs.Forgotten);
    }

    /// <summary>
    /// The entry count comes off the wire, so it is bounded by what actually arrived rather than
    /// trusted — an inflated count must not walk off the end of the buffer.
    /// </summary>
    [Fact]
    public void BatchForgetIgnoresACountLargerThanThePayload()
    {
        var fs = new RecordingFileSystem();
        using var harness = new DispatcherHarness(fs);

        var payload = new List<byte>();
        payload.AddRange(DispatcherHarness.Serialize(new FuseBatchForgetIn { Count = 1000 }));
        payload.AddRange(DispatcherHarness.Serialize(new FuseForgetOne { NodeId = 4, NLookup = 1 }));

        harness.Send(FuseOpCode.BatchForget, 0, payload.ToArray());

        Assert.Equal([(4ul, 1ul)], fs.Forgotten);
    }

    /* ---------- malformed input ---------- */

    [Fact]
    public void TruncatedPayloadIsRejectedWithEInval()
    {
        using var harness = new DispatcherHarness(new RecordingFileSystem());

        // fuse_getattr_in is 16 bytes; send 4.
        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new byte[] { 0, 0, 0, 0 });

        Assert.Equal(Errno.EINVAL, ReplyBytes.Errno(reply));
    }

    [Fact]
    public void UnterminatedNameIsRejectedWithEInval()
    {
        using var harness = new DispatcherHarness(new RecordingFileSystem());

        var reply = harness.Send(FuseOpCode.Lookup, FuseProtocol.RootId, "no-nul-here"u8);

        Assert.Equal(Errno.EINVAL, ReplyBytes.Errno(reply));
    }

    [Fact]
    public void EmptyNameIsRejectedWithEInval()
    {
        using var harness = new DispatcherHarness(new RecordingFileSystem());

        var reply = harness.Send(FuseOpCode.Lookup, FuseProtocol.RootId, new byte[] { 0 });

        Assert.Equal(Errno.EINVAL, ReplyBytes.Errno(reply));
    }

    /// <summary>
    /// Trailing extensions are counted in 8-byte units and sit after the operation payload. They
    /// must be excluded, or a name picks up the extension block as part of itself.
    /// </summary>
    [Fact]
    public void TrailingExtensionsAreExcludedFromThePayload()
    {
        var fs = new RecordingFileSystem();
        using var harness = new DispatcherHarness(fs);

        var payload = new List<byte>();
        payload.AddRange(DispatcherHarness.NameBytes("file"));
        payload.AddRange(new byte[8 - (payload.Count % 8)]); // pad the name region
        payload.AddRange(new byte[16]);                       // two 8-byte units of "extension"

        harness.Send(FuseOpCode.Lookup, FuseProtocol.RootId, payload.ToArray(), totalExtLen: 2);

        Assert.Equal(["file"], fs.Looked);
    }

    /* ---------- handler contract ---------- */

    private sealed class ThrowingFileSystem : FuseFileSystemBase
    {
        public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply) => throw new InvalidOperationException("boom");
    }

    [Fact]
    public void AHandlerThatThrowsFailsTheRequestRatherThanTheSession()
    {
        using var harness = new DispatcherHarness(new ThrowingFileSystem());

        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn());

        Assert.Equal(Errno.EIO, ReplyBytes.Errno(reply));
    }

    private sealed class SilentFileSystem : FuseFileSystemBase
    {
        public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply) => default; // replies to nothing
    }

    /// <summary>
    /// A request that is never answered would hang the calling process forever, so the dispatcher
    /// answers it.
    /// </summary>
    [Fact]
    public void AHandlerThatNeverRepliesStillProducesAReply()
    {
        using var harness = new DispatcherHarness(new SilentFileSystem());

        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn());

        Assert.Equal(Errno.EIO, ReplyBytes.Errno(reply));
    }

    /// <summary>
    /// Parks until explicitly released, so the handler is guaranteed to still be running when the
    /// dispatcher inspects its <see cref="ValueTask"/>. A handler that merely yields can finish
    /// first, which would make the "nothing on the wire yet" assertion below a coin flip.
    /// </summary>
    private sealed class GatedFileSystem : FuseFileSystemBase
    {
        private readonly TaskCompletionSource _gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.TrySetResult();

        public override async ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply)
        {
            await _gate.Task.ConfigureAwait(false);
            reply.Ok(new FuseAttr { Ino = context.NodeId, Mode = StatMode.RegularFile }, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// The async opt-in: a handler that completes on another thread later still gets its reply
    /// framed correctly, with the right unique.
    /// </summary>
    [Fact]
    public async Task AnAsyncHandlerRepliesAfterItResumes()
    {
        var fs = new GatedFileSystem();
        using var harness = new DispatcherHarness(fs);

        var expected = harness.NextUnique;
        var immediate = harness.Send(FuseOpCode.GetAttr, nodeId: 11, new FuseGetAttrIn());

        // The dispatcher returned while the handler is still parked, so nothing is on the wire.
        Assert.Empty(immediate);

        fs.Release();

        byte[] reply = [];
        for (var attempt = 0; attempt < 200 && reply.Length == 0; attempt++)
        {
            await Task.Delay(10);
            reply = harness.ReadReply();
        }

        Assert.NotEmpty(reply);
        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.Equal(expected, ReplyBytes.Unique(reply));
        Assert.Equal(11ul, ReplyBytes.PayloadAs<FuseAttrOut>(reply).Attr.Ino);
    }

    private sealed class DoubleReplyFileSystem : FuseFileSystemBase
    {
        public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply)
        {
            reply.Ok(new FuseAttr(), TimeSpan.Zero);
            reply.Error(Errno.EACCES);
            return default;
        }
    }

    /// <summary>
    /// A second reply reuses a <c>unique</c> the kernel has already retired, so it must never
    /// reach the wire. In debug builds the filesystem bug is surfaced rather than papered over.
    /// </summary>
    [Fact]
    public void ASecondReplyIsNeverWrittenToTheWire()
    {
        using var harness = new DispatcherHarness(new DoubleReplyFileSystem());

        var reply = harness.Send(FuseOpCode.GetAttr, FuseProtocol.RootId, new FuseGetAttrIn());

#if DEBUG
        // The throw is caught by the dispatcher and turned into a failed request, but the first
        // reply had already gone out, so that is what the kernel sees.
        Assert.Equal(0, ReplyBytes.Errno(reply));
#else
        Assert.Equal(0, ReplyBytes.Errno(reply));
#endif
        Assert.Equal((uint)(ReplyBytes.HeaderSize + 104), ReplyBytes.Length(reply));
    }

    /* ---------- directory listing ---------- */

    private sealed class DirectoryFileSystem : FuseFileSystemBase
    {
        public override ValueTask ReadDir(FuseCallContext context, ReadDirRequest request,
            DirectoryReply reply)
        {
            (ulong Inode, FuseFileType Type, string Name)[] entries =
            [
                (1, FuseFileType.Directory, "."),
                (1, FuseFileType.Directory, ".."),
                (2, FuseFileType.RegularFile, "hello.txt"),
            ];

            for (var i = (int)request.Offset; i < entries.Length; i++)
            {
                if (!reply.TryAdd(entries[i].Inode, (ulong)(i + 1), entries[i].Type, entries[i].Name))
                {
                    break;
                }
            }

            reply.Ok();
            return default;
        }
    }

    [Fact]
    public void ReadDirRepliesWithPackedEntries()
    {
        using var harness = new DispatcherHarness(new DirectoryFileSystem());

        var reply = harness.Send(FuseOpCode.ReadDir, FuseProtocol.RootId,
            new FuseReadIn { Size = 4096 });

        Assert.Equal(0, ReplyBytes.Errno(reply));

        // 32 (".") + 32 ("..") + 40 ("hello.txt")
        Assert.Equal((uint)(ReplyBytes.HeaderSize + 104), ReplyBytes.Length(reply));
    }

    /// <summary>
    /// A tight buffer must stop the listing cleanly rather than overflow: the kernel simply asks
    /// again from the last offset that fit.
    /// </summary>
    [Fact]
    public void ReadDirStopsAtTheKernelsBufferSize()
    {
        using var harness = new DispatcherHarness(new DirectoryFileSystem());

        // Room for two 32-byte entries but not the 40-byte third.
        var reply = harness.Send(FuseOpCode.ReadDir, FuseProtocol.RootId,
            new FuseReadIn { Size = 70 });

        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.Equal((uint)(ReplyBytes.HeaderSize + 64), ReplyBytes.Length(reply));
    }

    [Fact]
    public void ReadDirResumesFromTheGivenOffset()
    {
        using var harness = new DispatcherHarness(new DirectoryFileSystem());

        var reply = harness.Send(FuseOpCode.ReadDir, FuseProtocol.RootId,
            new FuseReadIn { Size = 4096, Offset = 2 });

        // Only "hello.txt" remains: 40 bytes.
        Assert.Equal((uint)(ReplyBytes.HeaderSize + 40), ReplyBytes.Length(reply));
    }

    [Fact]
    public void ReadDirAtTheEndRepliesEmpty()
    {
        using var harness = new DispatcherHarness(new DirectoryFileSystem());

        var reply = harness.Send(FuseOpCode.ReadDir, FuseProtocol.RootId,
            new FuseReadIn { Size = 4096, Offset = 3 });

        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.Equal((uint)ReplyBytes.HeaderSize, ReplyBytes.Length(reply));
    }

    /* ---------- base class defaults ---------- */

    private sealed class BareFileSystem : FuseFileSystemBase;

    [Theory]
    [InlineData(FuseOpCode.Lookup)]
    [InlineData(FuseOpCode.ReadLink)]
    [InlineData(FuseOpCode.Read)]
    [InlineData(FuseOpCode.ReadDir)]
    [InlineData(FuseOpCode.Access)]
    [InlineData(FuseOpCode.ListXAttr)]
    [InlineData(FuseOpCode.LSeek)]
    public void UnimplementedOperationsAnswerEnoSys(FuseOpCode opCode)
    {
        using var harness = new DispatcherHarness(new BareFileSystem());

        var payload = opCode switch
        {
            FuseOpCode.Lookup => DispatcherHarness.NameBytes("x"),
            FuseOpCode.ReadLink => [],
            FuseOpCode.Read or FuseOpCode.ReadDir =>
                DispatcherHarness.Serialize(new FuseReadIn { Size = 4096 }),
            FuseOpCode.Access => DispatcherHarness.Serialize(new FuseAccessIn()),
            FuseOpCode.ListXAttr => DispatcherHarness.Serialize(new FuseGetXAttrIn()),
            FuseOpCode.LSeek => DispatcherHarness.Serialize(new FuseLSeekIn()),
            _ => [],
        };

        var reply = harness.Send(opCode, FuseProtocol.RootId, payload);

        Assert.Equal(Errno.ENOSYS, ReplyBytes.Errno(reply));
    }

    /// <summary>
    /// STATFS defaults to zeroed statistics rather than ENOSYS, because <c>df</c> and some tools
    /// fail outright on a filesystem that refuses it.
    /// </summary>
    [Fact]
    public void StatFsSucceedsByDefault()
    {
        using var harness = new DispatcherHarness(new BareFileSystem());

        var reply = harness.Send(FuseOpCode.StatFs, FuseProtocol.RootId, ReadOnlySpan<byte>.Empty);

        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.Equal(4096u, ReplyBytes.PayloadAs<FuseStatFsOut>(reply).St.BSize);
    }

    [Fact]
    public void OpenSucceedsByDefaultWithNoFileHandle()
    {
        using var harness = new DispatcherHarness(new BareFileSystem());

        var reply = harness.Send(FuseOpCode.Open, 2, new FuseOpenIn());

        Assert.Equal(0, ReplyBytes.Errno(reply));
        Assert.Equal(0ul, ReplyBytes.PayloadAs<FuseOpenOut>(reply).Fh);
    }
}
