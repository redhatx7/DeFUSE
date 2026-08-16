namespace DeFUSE.Abi;

/// <summary>
/// Protocol-level constants from the kernel's <c>include/uapi/linux/fuse.h</c>.
/// </summary>
/// <remarks>
/// Ported against FUSE protocol <b>7.45</b>. Every value here is part of the kernel ABI: changing
/// one changes the bytes on the wire.
/// </remarks>
public static class FuseProtocol
{
    /// <summary>Highest protocol major version this library implements.</summary>
    public const uint KernelVersion = 7;

    /// <summary>Highest protocol minor version this library implements.</summary>
    public const uint KernelMinorVersion = 45;

    /// <summary>Lowest protocol minor version this library will negotiate down to.</summary>
    /// <remarks>
    /// 7.11 is where <c>fuse_entry_out</c>, <c>fuse_attr_out</c> and <c>fuse_open_out</c> reached
    /// their current sizes. Below that the reply structs are shorter and would need compat paths
    /// that no kernel from the last fifteen years exercises.
    /// </remarks>
    public const uint MinimumKernelMinorVersion = 11;

    /// <summary>The inode number of the filesystem root. Always 1.</summary>
    public const ulong RootId = 1;

    /// <summary>Smallest buffer the kernel will accept for a read on <c>/dev/fuse</c>.</summary>
    public const int MinReadBuffer = 8192;

    /// <summary>
    /// Slack added to <c>max_write</c> when sizing a request buffer, so a maximum-size WRITE
    /// payload plus its headers fits in a single read.
    /// </summary>
    public const int BufferHeaderSize = 4096;

    /// <summary>Offset of the trailing <c>name[]</c> within <c>struct fuse_dirent</c>.</summary>
    public const int DirentNameOffset = 24;

    /// <summary>Size of <c>fuse_init_out</c> when negotiating with a pre-7.5 kernel.</summary>
    public const int CompatInitOutSize = 8;

    /// <summary>Size of <c>fuse_init_out</c> when negotiating with a pre-7.23 kernel.</summary>
    public const int Compat22InitOutSize = 24;

    /// <summary>
    /// Round <paramref name="length"/> up to the kernel's 8-byte record alignment
    /// (<c>FUSE_REC_ALIGN</c>). Directory entries are padded to this boundary; getting it wrong
    /// silently corrupts <c>readdir</c> output.
    /// </summary>
    public static int RecordAlign(int length) => (length + 7) & ~7;

    /// <summary>Total on-wire size of a <c>fuse_dirent</c> carrying a name of the given length.</summary>
    public static int DirentSize(int nameLength) => RecordAlign(DirentNameOffset + nameLength);
}
