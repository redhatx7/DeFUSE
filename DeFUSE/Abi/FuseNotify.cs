using System.Runtime.InteropServices;

namespace DeFUSE.Abi;

// Unsolicited notifications sent from the filesystem to the kernel. These reuse the
// FuseOutHeader framing with `unique == 0` and the FuseNotifyCode in the `error` field.
//
// There is no struct for `fuse_secctx`-style trailing group arrays here for the same reason
// FuseDirent is absent: they end in flexible array members and are written, not marshalled.

/// <summary>Kernel <c>struct fuse_notify_poll_wakeup_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseNotifyPollWakeupOut
{
    public ulong Kh;
}

/// <summary>Kernel <c>struct fuse_notify_inval_inode_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseNotifyInvalInodeOut
{
    public ulong Ino;
    public long Off;
    public long Len;
}

/// <summary>Kernel <c>struct fuse_notify_inval_entry_out</c>. Followed by the entry name.</summary>
/// <remarks>
/// <see cref="Flags"/> is a real field, carrying
/// <see cref="FuseNotifyInvalEntryFlags.ExpireOnly"/>. go-fuse still models that word as padding,
/// which is why it cannot express expiry at all — do not "simplify" it back.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseNotifyInvalEntryOut
{
    public ulong Parent;
    public uint NameLen;
    public uint Flags;
}

/// <summary>
/// Kernel <c>struct fuse_notify_prune_out</c>. Followed by <see cref="Count"/> inode numbers, each
/// eight bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseNotifyPruneOut
{
    public uint Count;
    public uint Padding;
    public ulong Spare;
}

/// <summary>Kernel <c>struct fuse_notify_delete_out</c>. Followed by the entry name.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseNotifyDeleteOut
{
    public ulong Parent;
    public ulong Child;
    public uint NameLen;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_notify_store_out</c>. Followed by <c>size</c> bytes of data.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseNotifyStoreOut
{
    public ulong NodeId;
    public ulong Offset;
    public uint Size;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_notify_retrieve_out</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseNotifyRetrieveOut
{
    public ulong NotifyUnique;
    public ulong NodeId;
    public ulong Offset;
    public uint Size;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_secctx</c>. Followed by the context name, then the label.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseSecCtx
{
    public uint Size;
    public uint Padding;
}

/// <summary>Kernel <c>struct fuse_secctx_header</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct FuseSecCtxHeader
{
    /// <summary>Total size of all security contexts, including this header.</summary>
    public uint Size;

    public uint NrSecCtx;
}

/// <summary>
/// Kernel <c>struct fuse_ext_header</c> — header of a request extension.
/// </summary>
/// <remarks>
/// Made compatible with <see cref="FuseSecCtxHeader"/> by using type values above
/// <see cref="FuseExtType.MaxNrSecCtx"/>.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct FuseExtHeader
{
    /// <summary>Total size of this extension, including this header.</summary>
    public uint Size;

    /// <summary>See <see cref="FuseExtType"/>.</summary>
    public uint Type;
}

/// <summary>Kernel <c>enum fuse_ext_type</c>.</summary>
public enum FuseExtType : uint
{
    /// <summary>Types 0..31 are reserved for <c>fuse_secctx_header</c>.</summary>
    MaxNrSecCtx = 31,

    /// <summary>Supplementary group extension. Followed by <c>nr_groups</c> group IDs.</summary>
    Groups = 32,
}
