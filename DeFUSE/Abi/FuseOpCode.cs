namespace DeFUSE.Abi;

/// <summary>
/// Kernel <c>enum fuse_opcode</c>. Identifies the operation carried by a request header.
/// </summary>
public enum FuseOpCode : uint
{
    Lookup = 1,
    Forget = 2, // no reply
    GetAttr = 3,
    SetAttr = 4,
    ReadLink = 5,
    Symlink = 6,
    MkNod = 8,
    MkDir = 9,
    Unlink = 10,
    RmDir = 11,
    Rename = 12,
    Link = 13,
    Open = 14,
    Read = 15,
    Write = 16,
    StatFs = 17,
    Release = 18,
    FSync = 20,
    SetXAttr = 21,
    GetXAttr = 22,
    ListXAttr = 23,
    RemoveXAttr = 24,
    Flush = 25,
    Init = 26,
    OpenDir = 27,
    ReadDir = 28,
    ReleaseDir = 29,
    FSyncDir = 30,
    GetLk = 31,
    SetLk = 32,
    SetLkW = 33,
    Access = 34,
    Create = 35,
    Interrupt = 36,
    BMap = 37,
    Destroy = 38,
    Ioctl = 39,
    Poll = 40,
    NotifyReply = 41,
    BatchForget = 42, // no reply
    FAllocate = 43,
    ReadDirPlus = 44,
    Rename2 = 45,
    LSeek = 46,
    CopyFileRange = 47,
    SetupMapping = 48,
    RemoveMapping = 49,
    SyncFs = 50,
    TmpFile = 51,
    StatX = 52,

    /// <summary>
    /// COPY_FILE_RANGE with a 64-bit result, replacing the 32-bit count of
    /// <see cref="CopyFileRange"/>. Since 7.45.
    /// </summary>
    CopyFileRange64 = 53,

    /* CUSE specific operations */
    CuseInit = 4096,

    /* Reserved opcodes: helpful to detect structure endian-ness */
    CuseInitBSwapReserved = 1048576, // CUSE_INIT << 8
    FuseInitBSwapReserved = 436207616, // FUSE_INIT << 24
}

/// <summary>
/// Kernel <c>enum fuse_notify_code</c>. Used in the <c>error</c> field of an unsolicited
/// notification sent from the filesystem to the kernel.
/// </summary>
/// <remarks>
/// The kernel declares no upper bound here, so none is modelled. An invented sentinel is worse than
/// no sentinel: this enum used to end <c>CodeMax = 8</c>, which silently became a lie the moment
/// 7.44 assigned 8 to <see cref="IncEpoch"/> — a caller treating it as a bound would have generated
/// a real notification code on the wire.
/// </remarks>
public enum FuseNotifyCode
{
    Poll = 1,
    InvalInode = 2,
    InvalEntry = 3,
    Store = 4,
    Retrieve = 5,
    Delete = 6,
    Resend = 7,

    /// <summary>Invalidates every cached entry at once, by bumping a generation counter. Since 7.44.</summary>
    IncEpoch = 8,

    /// <summary>Asks the kernel to drop cached entries for a set of inodes. Since 7.45.</summary>
    Prune = 9,
}
