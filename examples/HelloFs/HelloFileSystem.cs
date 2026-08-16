using System.Text;
using DeFUSE.Abi;
using DeFUSE.FileSystem;

namespace HelloFs;

/// <summary>
/// A read-only filesystem containing a single file.
/// </summary>
/// <remarks>
/// Small enough to read in one sitting, but it exercises the whole path an ordinary
/// <c>ls</c>/<c>cat</c> takes: INIT, LOOKUP, GETATTR, OPENDIR, READDIR, OPEN, READ, RELEASE.
/// <para>
/// Every handler here is synchronous and returns <c>default</c>, which the dispatcher recognises
/// as completed and finishes without allocating a state machine or leaving the reader thread. A
/// filesystem backed by network or disk I/O would mark the same methods <c>async</c> instead —
/// same interface, no other change.
/// </para>
/// </remarks>
public sealed class HelloFileSystem : FuseFileSystemBase
{
    private const ulong RootInode = FuseProtocol.RootId;
    private const ulong FileInode = 2;

    private const string FileName = "hello.txt";

    private static readonly byte[] Content = "Hello from DeFUSE!\n"u8.ToArray();
    private static readonly byte[] FileNameBytes = Encoding.UTF8.GetBytes(FileName);

    /// <summary>How long the kernel may cache attributes and lookups. Nothing changes, so: a while.</summary>
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    private readonly ulong _startTime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public override ValueTask Init(FuseConnectionInfo connection)
    {
        Console.WriteLine(
            $"Negotiated FUSE {connection.ProtocolMajor}.{connection.ProtocolMinor}, " +
            $"max_write={connection.MaxWrite}, capabilities={connection.EnabledCapabilities}");
        return default;
    }

    public override ValueTask Lookup(FuseCallContext context, ReadOnlyMemory<byte> name,
        EntryReply reply)
    {
        if (context.NodeId != RootInode)
        {
            reply.Error(Errno.ENOTDIR);
            return default;
        }

        if (!name.Span.SequenceEqual(FileNameBytes))
        {
            // A successful "not found" rather than ENOENT, so the kernel caches the absence and
            // stops asking. Shell tab-completion probes a lot of names that are never there.
            reply.NotFound(CacheFor);
            return default;
        }

        reply.Ok(FileInode, generation: 1, FileAttributes(), CacheFor, CacheFor);
        return default;
    }

    public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
        AttrReply reply)
    {
        switch (context.NodeId)
        {
            case RootInode:
                reply.Ok(RootAttributes(), CacheFor);
                return default;

            case FileInode:
                reply.Ok(FileAttributes(), CacheFor);
                return default;

            default:
                reply.Error(Errno.ENOENT);
                return default;
        }
    }

    public override ValueTask OpenDir(FuseCallContext context, OpenRequest request, OpenReply reply)
    {
        if (context.NodeId != RootInode)
        {
            reply.Error(Errno.ENOTDIR);
            return default;
        }

        // No per-open state to track, so no handle is needed.
        reply.Ok(fileHandle: 0);
        return default;
    }

    public override ValueTask ReadDir(FuseCallContext context, ReadDirRequest request,
        DirectoryReply reply)
    {
        if (context.NodeId != RootInode)
        {
            reply.Error(Errno.ENOTDIR);
            return default;
        }

        // "." and ".." are ordinary entries as far as the protocol is concerned; the kernel does
        // not synthesise them.
        var entries = new (ulong Inode, FuseFileType Type, string Name)[]
        {
            (RootInode, FuseFileType.Directory, "."),
            (RootInode, FuseFileType.Directory, ".."),
            (FileInode, FuseFileType.RegularFile, FileName),
        };

        // Offset is the resume cookie handed out last time, so it doubles as the index to start
        // from. Adding entries stops at the first refusal: the kernel's buffer is full and it will
        // ask again from the last offset that fit.
        for (var i = (int)request.Offset; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (!reply.TryAdd(entry.Inode, (ulong)(i + 1), entry.Type, entry.Name))
            {
                break;
            }
        }

        reply.Ok();
        return default;
    }

    public override ValueTask Open(FuseCallContext context, OpenRequest request, OpenReply reply)
    {
        if (context.NodeId != FileInode)
        {
            reply.Error(Errno.EISDIR);
            return default;
        }

        if (!request.IsReadOnly)
        {
            reply.Error(Errno.EACCES);
            return default;
        }

        reply.Ok(fileHandle: 0, FuseOpenOutFlags.KeepCache);
        return default;
    }

    public override ValueTask Read(FuseCallContext context, ReadRequest request, DataReply reply)
    {
        if (context.NodeId != FileInode)
        {
            reply.Error(Errno.ENOENT);
            return default;
        }

        if (request.Offset >= (ulong)Content.Length)
        {
            // An empty reply is end-of-file. Replying with fewer bytes than asked for is the only
            // way to signal it, so it has to be deliberate.
            reply.Ok(ReadOnlySpan<byte>.Empty);
            return default;
        }

        var start = (int)request.Offset;
        var length = Math.Min((int)request.Size, Content.Length - start);
        reply.Ok(Content.AsSpan(start, length));
        return default;
    }

    public override ValueTask StatFs(FuseCallContext context, StatFsReply reply)
    {
        reply.Ok(new FuseKStatFs
        {
            BSize = 4096,
            FrSize = 4096,
            NameLen = 255,
            Files = 2,
        });

        return default;
    }

    private FuseAttr RootAttributes() => new()
    {
        Ino = RootInode,
        Mode = StatMode.Directory | 0b101_101_101, // dr-xr-xr-x
        NLink = 2,
        Size = 4096,
        BlkSize = 4096,
        ATime = _startTime,
        MTime = _startTime,
        CTime = _startTime,
        Uid = Ownership.Uid,
        Gid = Ownership.Gid,
    };

    private FuseAttr FileAttributes() => new()
    {
        Ino = FileInode,
        Mode = StatMode.RegularFile | 0b100_100_100, // -r--r--r--
        NLink = 1,
        Size = (ulong)Content.Length,
        Blocks = (ulong)((Content.Length + 511) / 512), // st_blocks counts 512-byte units
        BlkSize = 4096,
        ATime = _startTime,
        MTime = _startTime,
        CTime = _startTime,
        Uid = Ownership.Uid,
        Gid = Ownership.Gid,
    };
}

/// <summary>
/// The effective user and group of the mounting process.
/// </summary>
/// <remarks>
/// Files are reported as owned by whoever mounted the filesystem. Reporting root instead would
/// make an unprivileged mount look unreadable to the very user who created it.
/// </remarks>
internal static partial class Ownership
{
    public static uint Uid { get; } = GetEuid();

    public static uint Gid { get; } = GetEgid();

    [System.Runtime.InteropServices.LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEuid();

    [System.Runtime.InteropServices.LibraryImport("libc", EntryPoint = "getegid")]
    private static partial uint GetEgid();
}
