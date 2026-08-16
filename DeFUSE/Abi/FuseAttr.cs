using System.Runtime.InteropServices;

namespace DeFUSE.Abi;

/// <summary>
/// Kernel <c>struct fuse_attr</c> — the inode metadata carried by LOOKUP, GETATTR and friends.
/// </summary>
/// <remarks>88 bytes.</remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseAttr
{
    public ulong Ino;
    public ulong Size;
    public ulong Blocks;
    public ulong ATime;
    public ulong MTime;
    public ulong CTime;
    public uint ATimeNsec;
    public uint MTimeNsec;
    public uint CTimeNsec;

    /// <summary>File type and permission bits, as in <c>struct stat.st_mode</c>.</summary>
    public uint Mode;

    public uint NLink;
    public uint Uid;
    public uint Gid;
    public uint Rdev;
    public uint BlkSize;

    /// <summary>See <see cref="FuseAttrFlags"/>.</summary>
    public uint Flags;
}

/// <summary>
/// Kernel <c>struct fuse_sx_time</c>. Bit-for-bit compatible with the <c>statx(2)</c> ABI.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseSxTime
{
    public long TvSec;
    public uint TvNsec;
    public int Reserved;
}

/// <summary>
/// Kernel <c>struct fuse_statx</c>. Bit-for-bit compatible with the <c>statx(2)</c> ABI.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FuseStatX
{
    public uint Mask;
    public uint BlkSize;
    public ulong Attributes;
    public uint NLink;
    public uint Uid;
    public uint Gid;
    public ushort Mode;
    public fixed ushort Spare0[1];
    public ulong Ino;
    public ulong Size;
    public ulong Blocks;
    public ulong AttributesMask;
    public FuseSxTime ATime;
    public FuseSxTime BTime;
    public FuseSxTime CTime;
    public FuseSxTime MTime;
    public uint RdevMajor;
    public uint RdevMinor;
    public uint DevMajor;
    public uint DevMinor;
    public fixed ulong Spare2[14];
}

/// <summary>
/// Kernel <c>struct fuse_kstatfs</c> — the filesystem-wide statistics returned by STATFS.
/// </summary>
/// <remarks>80 bytes.</remarks>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct FuseKStatFs
{
    public ulong Blocks;
    public ulong BFree;
    public ulong BAvail;
    public ulong Files;
    public ulong FFree;
    public uint BSize;
    public uint NameLen;
    public uint FrSize;
    public uint Padding;
    public fixed uint Spare[6];
}

/// <summary>Kernel <c>struct fuse_file_lock</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseFileLock
{
    public ulong Start;
    public ulong End;
    public uint Type;

    /// <summary>Thread group id of the lock owner.</summary>
    public uint Pid;
}
