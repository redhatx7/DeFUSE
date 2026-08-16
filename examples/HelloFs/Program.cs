using DeFUSE.Mount;
using DeFUSE.Session;
using HelloFs;

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: HelloFs <mountpoint>");
    Console.Error.WriteLine();
    Console.Error.WriteLine("Mounts a read-only filesystem containing a single hello.txt.");
    Console.Error.WriteLine("Stop it with Ctrl+C, or from another shell with: fusermount3 -u <mountpoint>");
    return 2;
}

var mountPoint = Path.GetFullPath(args[0]);

var options = MountOptions.Create()
    .WithFsName("hellofs")
    .WithSubType("defuse")
    .AsReadOnly()
    .Build();

using var mount = FuseMounter.Mount(mountPoint, options);
using var session = new FuseSession(mount, new HelloFileSystem());

using var shutdown = new CancellationTokenSource();

Console.CancelKeyPress += (_, eventArgs) =>
{
    // Cancel the default kill so the session can unmount cleanly; without that the mount point is
    // left behind as a stale "Transport endpoint is not connected" entry.
    eventArgs.Cancel = true;
    Console.WriteLine();
    Console.WriteLine("Unmounting...");
    shutdown.Cancel();
};

Console.WriteLine($"Mounted on {mountPoint}. Try:  cat {Path.Combine(mountPoint, "hello.txt")}");

try
{
    await session.RunAsync(shutdown.Token);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Session failed: {ex.Message}");
    return 1;
}

return 0;
