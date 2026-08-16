using System.Text;
using DeFUSE.Abi;
using DeFUSE.FileSystem;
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
            Directory.Delete(mountPoint, recursive: true);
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
            Directory.Delete(mountPoint, recursive: true);
        }
    }

    /// <summary>Mounts, waits for the handshake, runs <paramref name="body"/>, then tears down.</summary>
    private static async Task RunMountCycle(string mountPoint, Func<Task> body)
    {
        using var shutdown = new CancellationTokenSource();

        var mount = FuseMounter.Mount(mountPoint,
            MountOptions.Create().WithFsName("defuse-test").AsReadOnly().Build());

        var fuse = new FuseSession(mount, new TinyFileSystem());
        Task session;

        try
        {
            session = fuse.RunAsync(shutdown.Token);

            // The kernel completes the mount lazily, so the handshake lands shortly after.
            await WaitUntil(() => fuse.Connection is not null, TimeSpan.FromSeconds(10));

            Assert.Equal(FuseProtocol.KernelVersion, fuse.Connection!.ProtocolMajor);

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

        var mount = FuseMounter.Mount(mountPoint, MountOptions.Create().AsReadOnly().Build());
        var fuse = new FuseSession(mount, new TinyFileSystem());

        try
        {
            var session = fuse.RunAsync();
            await WaitUntil(() => fuse.Connection is not null, TimeSpan.FromSeconds(10));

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
            Directory.Delete(mountPoint, recursive: true);
        }
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("Condition was not met within the timeout.");
    }

    private static bool IsMounted(string path) =>
        File.ReadAllLines("/proc/self/mounts")
            .Any(line => line.Split(' ') is [_, var target, ..] && target == path);

    private static int OpenDescriptorCount() => Directory.GetFileSystemEntries("/proc/self/fd").Length;
}
