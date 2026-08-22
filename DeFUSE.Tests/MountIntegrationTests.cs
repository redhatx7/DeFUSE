using System.Text;
using DeFUSE.Abi;
using DeFUSE.FileSystem;
using DeFUSE.Interop;
using DeFUSE.Mount;
using DeFUSE.Session;

namespace DeFUSE.Tests;

/// <summary>
/// Marks a test that mounts a real filesystem.
/// </summary>
/// <remarks>
/// These need <c>/dev/fuse</c>, <c>fusermount3</c> on PATH, and a loadable libfuse3 — none of which
/// a CI container or a build sandbox reliably has. Opt in with <c>DEFUSE_INTEGRATION=1</c>.
/// </remarks>
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("DEFUSE_INTEGRATION") != "1")
        {
            Skip = "Set DEFUSE_INTEGRATION=1 to run tests that mount a real filesystem.";
        }
    }
}

/// <summary>
/// Mounts a filesystem for real and drives it through the kernel with ordinary file operations.
/// </summary>
/// <remarks>
/// Everything else in this suite verifies bytes in isolation. This is the test that proves the
/// pieces fit: libfuse mounts, the descriptor is usable, the handshake completes, and the kernel's
/// own VFS is satisfied by the replies.
/// </remarks>
public class MountIntegrationTests
{
    private const string FileName = "hello.txt";
    private static readonly byte[] Content = "Hello from DeFUSE!\n"u8.ToArray();

    private sealed class TinyFileSystem : FuseFileSystemBase
    {
        private const ulong RootInode = FuseProtocol.RootId;
        private const ulong FileInode = 2;

        private static readonly byte[] NameBytes = Encoding.UTF8.GetBytes(FileName);
        private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(1);

        public override ValueTask Lookup(FuseCallContext context, ReadOnlyMemory<byte> name,
            EntryReply reply)
        {
            if (context.NodeId != RootInode || !name.Span.SequenceEqual(NameBytes))
            {
                reply.NotFound(Ttl);
                return default;
            }

            reply.Ok(FileInode, 1, FileAttr(), Ttl, Ttl);
            return default;
        }

        public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request,
            AttrReply reply)
        {
            if (context.NodeId == RootInode)
            {
                reply.Ok(RootAttr(), Ttl);
            }
            else if (context.NodeId == FileInode)
            {
                reply.Ok(FileAttr(), Ttl);
            }
            else
            {
                reply.Error(Errno.ENOENT);
            }

            return default;
        }

        public override ValueTask ReadDir(FuseCallContext context, ReadDirRequest request,
            DirectoryReply reply)
        {
            (ulong Inode, FuseFileType Type, string Name)[] entries =
            [
                (RootInode, FuseFileType.Directory, "."),
                (RootInode, FuseFileType.Directory, ".."),
                (FileInode, FuseFileType.RegularFile, FileName),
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

        /// <summary>Deliberately asynchronous, so the mount exercises the detached reply path.</summary>
        public override async ValueTask Read(FuseCallContext context, ReadRequest request,
            DataReply reply)
        {
            await Task.Yield();

            if (context.NodeId != FileInode || request.Offset >= (ulong)Content.Length)
            {
                reply.Ok(ReadOnlySpan<byte>.Empty);
                return;
            }

            var start = (int)request.Offset;
            reply.Ok(Content.AsSpan(start, Math.Min((int)request.Size, Content.Length - start)));
        }

        private static FuseAttr RootAttr() => new()
        {
            Ino = RootInode,
            Mode = StatMode.Directory | 0b101_101_101,
            NLink = 2,
            Size = 4096,
            BlkSize = 4096,
        };

        private static FuseAttr FileAttr() => new()
        {
            Ino = FileInode,
            Mode = StatMode.RegularFile | 0b100_100_100,
            NLink = 1,
            Size = (ulong)Content.Length,
            BlkSize = 4096,
        };
    }

    [IntegrationFact]
    public async Task MountsAndServesRealFileOperations()
    {
        var mountPoint = Directory.CreateTempSubdirectory("defuse-test-").FullName;

        try
        {
            await RunMountCycle(mountPoint, async () =>
            {
                // readdir
                var entries = Directory.GetFileSystemEntries(mountPoint)
                    .Select(Path.GetFileName)
                    .ToArray();
                Assert.Equal([FileName], entries);

                // stat
                var file = new FileInfo(Path.Combine(mountPoint, FileName));
                Assert.True(file.Exists);
                Assert.Equal(Content.Length, file.Length);

                // read, which goes through the asynchronous handler
                Assert.Equal(Content, await File.ReadAllBytesAsync(file.FullName));

                // a name that is not there
                Assert.False(File.Exists(Path.Combine(mountPoint, "missing.txt")));
            });

            Assert.False(IsMounted(mountPoint));
        }
        finally
        {
            DeleteMountPoint(mountPoint);
        }
    }

    /// <summary>
    /// A mount and unmount must return every descriptor it opened.
    /// </summary>
    /// <remarks>
    /// Measured across repeated cycles after a warm-up, never the first. A cold process also pays
    /// for lazy assembly loading and thread-pool growth, both of which open descriptors that stay
    /// open and have nothing to do with this library — measuring that would report a leak that is
    /// not there.
    /// <para>
    /// The assertion is that the count does not grow <i>per cycle</i>, rather than that it is
    /// exactly equal: the pool may still add or retire a thread (each costs an epoll and an
    /// eventfd) between measurements. Each session opens three descriptors — libfuse's own, our
    /// duplicate, and the shutdown eventfd — so a genuine leak would show up as roughly
    /// <c>3 x Cycles</c> and cannot hide inside the tolerance.
    /// </para>
    /// </remarks>
    [IntegrationFact]
    public async Task ReleasesEveryDescriptorItOpens()
    {
        const int Cycles = 5;
        const int PoolNoiseTolerance = 4;

        var mountPoint = Directory.CreateTempSubdirectory("defuse-fd-").FullName;

        try
        {
            // Warm-up: absorbs one-time assembly loading and thread-pool growth.
            await RunMountCycle(mountPoint, () => Task.CompletedTask);
            await RunMountCycle(mountPoint, () => Task.CompletedTask);

            var before = OpenDescriptorCount();

            for (var i = 0; i < Cycles; i++)
            {
                await RunMountCycle(mountPoint, () => Task.CompletedTask);
            }

            var after = OpenDescriptorCount();
            var growth = after - before;

            Assert.True(growth <= PoolNoiseTolerance,
                $"Descriptors grew by {growth} across {Cycles} mount cycles " +
                $"({before} -> {after}); a per-cycle leak would be about {3 * Cycles}.");
        }
        finally
        {
            DeleteMountPoint(mountPoint);
        }
    }

    /// <summary>Mounts, waits for the handshake, runs <paramref name="body"/>, then tears down.</summary>
    private static async Task RunMountCycle(string mountPoint, Func<Task> body)
    {
        using var shutdown = new CancellationTokenSource();

        var mount = FuseMounter.Mount(mountPoint,
            FuseMountOptions.Create().WithFsName("defuse-test").AsReadOnly().Build());

        var fuse = new FuseSession(mount, new TinyFileSystem());
        Task session;

        try
        {
            session = fuse.RunAsync(shutdown.Token);

            // The kernel completes the mount lazily, so the handshake lands shortly after. Ready
            // faults rather than hanging if it never does, which is what turns a broken mount into
            // a failed assertion instead of a stuck test run.
            var connection = await fuse.Ready.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(FuseProtocol.KernelVersion, connection.ProtocolMajor);

            await body();
        }
        finally
        {
            await shutdown.CancelAsync();
            fuse.Dispose();
            mount.Dispose();
        }

        await session.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [IntegrationFact]
    public async Task UnmountingFromOutsideStopsTheSession()
    {
        var mountPoint = Directory.CreateTempSubdirectory("defuse-test-").FullName;

        var mount = FuseMounter.Mount(mountPoint, FuseMountOptions.Create().AsReadOnly().Build());
        var fuse = new FuseSession(mount, new TinyFileSystem());

        try
        {
            var session = fuse.RunAsync();
            await fuse.Ready.WaitAsync(TimeSpan.FromSeconds(10));

            // An external `fusermount3 -u` is the normal way a mount ends. The kernel sends
            // DESTROY and then the device reports ENODEV, which must end the loop by itself
            // rather than needing a cancellation.
            using var unmount = System.Diagnostics.Process.Start("fusermount3", ["-u", mountPoint]);
            await unmount!.WaitForExitAsync();
            Assert.Equal(0, unmount.ExitCode);

            await session.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(IsMounted(mountPoint));
        }
        finally
        {
            fuse.Dispose();
            mount.Dispose();
            DeleteMountPoint(mountPoint);
        }
    }

    /// <summary>
    /// A filesystem whose <c>Init</c> refuses the mount.
    /// </summary>
    /// <remarks>
    /// The property under test is the one fuser records as a regression: a failure here has to
    /// reach the caller <i>with nothing left mounted</i>. A mount point that survives has no
    /// server behind it, so every process that touches it blocks forever.
    /// </remarks>
    private sealed class RefusingFileSystem : FuseFileSystemBase
    {
        public override ValueTask Init(FuseConnectionInfo connection) =>
            throw new InvalidOperationException("deliberate failure from a test filesystem's Init");
    }

    [IntegrationFact]
    public async Task AFailingInitLeavesNothingMounted()
    {
        var mountPoint = Directory.CreateTempSubdirectory("defuse-init-").FullName;

        try
        {
            // Both in `using`s, exactly as the failure path expects a caller to hold them: the
            // session does not own the mount, so unwinding is what unmounts.
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using var mount = FuseMounter.Mount(mountPoint,
                    FuseMountOptions.Create().WithFsName("defuse-init").AsReadOnly().Build());
                using var fuse = new FuseSession(mount, new RefusingFileSystem());

                await fuse.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
            });

            Assert.False(IsMounted(mountPoint),
                "a mount left behind by a failed Init has nothing serving it, so every access to " +
                "it would block indefinitely");
        }
        finally
        {
            DeleteMountPoint(mountPoint);
        }
    }

    /// <summary>
    /// The ACL refuses a caller the kernel was willing to let through, on a real mount.
    /// </summary>
    /// <remarks>
    /// Everything else about caller filtering is proved offline, against synthesised request
    /// bytes. This is the leg that cannot be: that the uid the <i>kernel</i> puts in a request
    /// header — from the task that actually called <c>stat(2)</c> — is the one the check reads, and
    /// that refusing it surfaces to that caller as <c>EACCES</c> rather than as a hang.
    /// <para>
    /// The session is told it belongs to somebody else instead of the test running as somebody
    /// else, which would need root and a mount the kernel opens to all users
    /// (<c>user_allow_other</c> in <c>/etc/fuse.conf</c>). The comparison being exercised is the
    /// same one either way.
    /// </para>
    /// </remarks>
    [IntegrationFact]
    public async Task AForeignCallerIsRefusedOnARealMount()
    {
        var mountPoint = Directory.CreateTempSubdirectory("defuse-acl-").FullName;
        using var shutdown = new CancellationTokenSource();

        using var mount = FuseMounter.Mount(mountPoint,
            FuseMountOptions.Create().WithFsName("defuse-acl").AsReadOnly().Build());

        // Owned by a uid this process does not have, so every request it makes reads as foreign.
        var fuse = new FuseSession(mount.Device, mount.MountPoint, FuseSessionAcl.Owner,
            new TinyFileSystem(), options: null, logger: null, ownerUid: 4321);

        try
        {
            var session = fuse.RunAsync(shutdown.Token);
            await fuse.Ready.WaitAsync(TimeSpan.FromSeconds(10));

            // LOOKUP is filtered, so the kernel's own VFS reports the refusal to the caller. The
            // exception type is the assertion: .NET localises the message, and EACCES is the only
            // errno that maps to this type here.
            Assert.Throws<UnauthorizedAccessException>(
                () => File.ReadAllBytes(Path.Combine(mountPoint, FileName)));

            await shutdown.CancelAsync();
            await session.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            fuse.Dispose();
            mount.Dispose();
            DeleteMountPoint(mountPoint);
        }
    }

    /// <summary>
    /// Teardown checks its own work: the mount table must not still list the mount point when
    /// <see cref="FuseMount.Dispose"/> returns.
    /// </summary>
    /// <remarks>
    /// <c>fuse_session_unmount</c> returns <c>void</c> and swallows every failure, so this is the
    /// only place the outcome can be observed. Run with a file held open, which is the case that
    /// would leave an eager unmount reporting EBUSY.
    /// </remarks>
    [IntegrationFact]
    public async Task UnmountIsVerifiedAgainstTheMountTable()
    {
        var mountPoint = Directory.CreateTempSubdirectory("defuse-umount-").FullName;

        try
        {
            await RunMountCycle(mountPoint, async () =>
            {
                await using var open = File.OpenRead(Path.Combine(mountPoint, FileName));
                Assert.True(IsMounted(mountPoint));
            });

            Assert.False(IsMounted(mountPoint));
        }
        finally
        {
            DeleteMountPoint(mountPoint);
        }
    }

    /// <summary>
    /// Removes a temporary mount point, refusing to walk into one that is still mounted.
    /// </summary>
    /// <remarks>
    /// A recursive delete on a mount whose server has gone away blocks in the kernel and never
    /// returns, so a bug anywhere above would stop being a failed assertion and become a test run
    /// that hangs forever — taking the mount point with it, which then blocks anything that reads
    /// the containing directory. Detaching first keeps a failure diagnosable and the machine
    /// usable.
    /// </remarks>
    private static void DeleteMountPoint(string mountPoint)
    {
        if (IsMounted(mountPoint))
        {
            LibC.Umount2(mountPoint, LibC.MNT_DETACH);
        }

        if (!IsMounted(mountPoint))
        {
            Directory.Delete(mountPoint, recursive: true);
        }
    }

    private static bool IsMounted(string path) =>
        File.ReadAllLines("/proc/self/mounts")
            .Any(line => line.Split(' ') is [_, var target, ..] && target == path);

    private static int OpenDescriptorCount() => Directory.GetFileSystemEntries("/proc/self/fd").Length;
}
