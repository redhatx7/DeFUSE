using System.Runtime.InteropServices;

namespace DeFUSE.Abi;

/// <summary>
/// Kernel <c>struct fuse_in_header</c>. Prefixes every request read from <c>/dev/fuse</c>.
/// </summary>
/// <remarks>40 bytes. <see cref="Len"/> covers this header plus the operation payload.</remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseInHeader
{
    public uint Len;
    public uint OpCode;
    public ulong Unique;
    public ulong NodeId;
    public uint Uid;
    public uint Gid;
    public uint Pid;

    /// <summary>Length of trailing extensions, in 8-byte units.</summary>
    public ushort TotalExtLen;

    public ushort Padding;
}

/// <summary>
/// Kernel <c>struct fuse_out_header</c>. Prefixes every reply written to <c>/dev/fuse</c>.
/// </summary>
/// <remarks>
/// 16 bytes. <see cref="Error"/> is a <b>negative</b> errno on failure and 0 on success; an error
/// reply carries no payload, so <see cref="Len"/> is exactly 16.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseOutHeader
{
    public uint Len;
    public int Error;
    public ulong Unique;
}
