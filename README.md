# DeFUSE ⚡

**DeFUSE** is a minimalistic C# toolkit for writing Linux filesystems in userspace. It talks the
FUSE kernel protocol directly rather than wrapping libfuse's callback machinery, which keeps the
whole request path in managed code and visible to you.

For fun, I was studying distributed filesystems, and since C# is my favourite language I decided to
build a FUSE binding for it. Linux only — no BSD or macOS support.

```csharp
public sealed class HelloFileSystem : FuseFileSystemBase
{
    public override ValueTask GetAttr(FuseCallContext context, GetAttrRequest request, AttrReply reply)
    {
        reply.Ok(new FuseAttr { Ino = context.NodeId, Mode = StatMode.RegularFile | 0b100_100_100 },
                 TimeSpan.FromMinutes(1));
        return default;   // synchronous: no allocation, no thread hop
    }
}

using var mount = FuseMounter.Mount("/tmp/hellofs", MountOptions.Create().AsReadOnly().Build());
using var session = new FuseSession(mount, new HelloFileSystem());
await session.RunAsync(cancellationToken);
```

## Features

- **Direct kernel access.** libfuse is used only to mount, unmount, and hand back the
  `/dev/fuse` descriptor. Every protocol message is decoded and encoded in C# against the kernel
  ABI — no `fuse_lowlevel_ops` table, no `fuse_session_loop`.
- **Sync and async in one interface.** Handlers return `ValueTask`. Return `default` and your
  handler never leaves the reader thread and allocates nothing; mark it `async` and the dispatcher
  detaches it so you can await network or disk I/O. Same interface either way.
- **Implement only what you support.** `FuseFileSystemBase` answers `ENOSYS` for everything, and
  the kernel stops asking for most of it after the first refusal.
- **Byte-honest API.** Filenames are `ReadOnlyMemory<byte>`, because Linux filenames are byte
  strings and `string` is lossy at that boundary.
- **NativeAOT-ready.** The library is `IsAotCompatible`; the example publishes to a ~2 MB
  self-contained binary with no runtime dependency.
- **The ABI is pinned by tests.** Every kernel struct's size is asserted against values taken from
  the real `linux/fuse.h`, so layout drift fails the build rather than corrupting the wire.

## Try it

```bash
mkdir -p /tmp/hellofs
dotnet run --project examples/HelloFs -- /tmp/hellofs &
ls -la /tmp/hellofs
cat /tmp/hellofs/hello.txt
fusermount3 -u /tmp/hellofs
```

Requires `/dev/fuse` to be accessible and `fusermount3` on `PATH`. The versioned libfuse soname is
resolved automatically, so the `-devel`/`-dev` package is **not** needed.

## Status

Early-stage, but the read path is real: a filesystem mounts and serves `ls`, `stat` and `cat`
through the kernel's own VFS.

**Implemented** — INIT handshake, LOOKUP, GETATTR, READLINK, OPEN/OPENDIR, READ, READDIR,
RELEASE/RELEASEDIR, FLUSH, STATFS, ACCESS, GETXATTR/LISTXATTR, LSEEK, FORGET/BATCH_FORGET,
INTERRUPT, DESTROY, clean unmount.

**Not yet** — the write path (WRITE, SETATTR, CREATE, MKDIR, UNLINK, RENAME, …), locking, ioctl,
poll, READDIRPLUS, and kernel notifications. Each currently answers `ENOSYS`.

## Testing

```bash
dotnet test                       # 299 tests; no mount, no root, no /dev/fuse required
DEFUSE_INTEGRATION=1 dotnet test  # adds 3 tests that mount a real filesystem
```

The offline tests are not mocks: they drive the real channel and dispatcher over a `pipe` and
assert the exact bytes the kernel would see.

## Roadmap

- The write path, so filesystems can be more than read-only.
- Kernel notifications (inode and entry invalidation).
- `FUSE_DEV_IOC_CLONE` for multiple reader threads on one mount.
