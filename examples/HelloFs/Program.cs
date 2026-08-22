using DeFUSE.Mount;
using DeFUSE.Session;
using HelloFs;

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: HelloFs <mountpoint> [--allow-other | --allow-root]");
    Console.Error.WriteLine();
    Console.Error.WriteLine("Mounts a read-only filesystem containing a single hello.txt.");
    Console.Error.WriteLine();
    Console.Error.WriteLine("By default only the mounting user may reach it. --allow-other opens");
    Console.Error.WriteLine("it to everyone; --allow-root admits root as well as the owner. Both");
    Console.Error.WriteLine("need 'user_allow_other' in /etc/fuse.conf, or root.");
    Console.Error.WriteLine();
    Console.Error.WriteLine("Stop it with Ctrl+C, or from another shell with: fusermount3 -u <mountpoint>");
    return 2;
}

var mountPoint = Path.GetFullPath(args[0]);

var builder = FuseMountOptions.Create()
    .WithFsName("hellofs")
    .WithSubType("defuse")
    .AsReadOnly();

foreach (var flag in args.Skip(1))
{
    switch (flag)
    {
        case "--allow-other":
            builder.AllowAllUsers();
            break;

        case "--allow-root":
            builder.AllowRootAndOwner();
            break;

        default:
            Console.Error.WriteLine($"Unknown option '{flag}'.");
            return 2;
    }
}

var options = builder.Build();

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

Console.WriteLine($"Mounting on {mountPoint} for {mount.Acl}...");

try
{
    var serving = session.RunAsync(shutdown.Token);

    try
    {
        // The handshake happens before anything is served, so this is the point at which the mount
        // is genuinely usable — printing before it would invite the reader to race the kernel.
        await session.Ready;
        Console.WriteLine($"Mounted. Try:  cat {Path.Combine(mountPoint, "hello.txt")}");
    }
    catch (Exception)
    {
        // Ready and RunAsync fail together. Swallowing it here rather than reporting it twice
        // still counts as observing it, which keeps a start-up failure nobody looked at from
        // resurfacing later as an unobserved task exception.
    }

    await serving;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Session failed: {ex.Message}");
    return 1;
}

return 0;
