using DeFUSE.Abi;

namespace DeFUSE.Tests;

/// <summary>
/// Locks the ABI layer's enum values to the kernel's own definitions.
/// </summary>
/// <remarks>
/// <see cref="AbiLayoutTests"/> pins every struct's size, which catches a wrong field width. Nothing
/// pinned enum <i>values</i>, and that gap shipped a defect: <c>FuseNotifyCode</c> ended
/// <c>CodeMax = 8</c>, an invented sentinel that silently became a lie when 7.44 assigned 8 to
/// <c>FUSE_NOTIFY_INC_EPOCH</c>. A caller treating it as a bound would have put a real notification
/// code on the wire.
/// <para>
/// The table below is the kernel's, transcribed from <c>/usr/include/linux/fuse.h</c> at protocol
/// 7.45 — the same discipline as <see cref="AbiLayoutTests.KernelSizes"/>, whose values came from
/// the C compiler. It is deliberately not parsed from the header at run time: this suite is
/// hermetic, needing no mount, no root and no <c>/dev/fuse</c>, and reading kernel headers would
/// make it skip or fail in exactly the containers CI runs in.
/// </para>
/// <para>
/// <b>The assertion that matters is the second one.</b> Checking that each declared member has the
/// right value would not have caught <c>CodeMax</c>, because nobody writes a table row for a member
/// the kernel does not have. Checking that the two sets are <i>equal</i> does.
/// </para>
/// </remarks>
public class AbiEnumTests
{
    /// <summary>
    /// A <c>[Flags]</c> enum's zero member names "no bits set". It is a C# idiom rather than a
    /// kernel constant, so it is exempt — but only on a flags enum, which is why
    /// <see cref="FuseFileType.Unknown"/> (a real <c>DT_UNKNOWN</c>) still has to appear below.
    /// </summary>
    private const string FlagsIdiomMember = "None";

    private static readonly Dictionary<Type, Dictionary<string, ulong>> KernelValues = new()
    {
        [typeof(FuseOpCode)] = new()
        {
            ["Lookup"] = 1, ["Forget"] = 2, ["GetAttr"] = 3, ["SetAttr"] = 4, ["ReadLink"] = 5,
            ["Symlink"] = 6, ["MkNod"] = 8, ["MkDir"] = 9, ["Unlink"] = 10, ["RmDir"] = 11,
            ["Rename"] = 12, ["Link"] = 13, ["Open"] = 14, ["Read"] = 15, ["Write"] = 16,
            ["StatFs"] = 17, ["Release"] = 18, ["FSync"] = 20, ["SetXAttr"] = 21,
            ["GetXAttr"] = 22, ["ListXAttr"] = 23, ["RemoveXAttr"] = 24, ["Flush"] = 25,
            ["Init"] = 26, ["OpenDir"] = 27, ["ReadDir"] = 28, ["ReleaseDir"] = 29,
            ["FSyncDir"] = 30, ["GetLk"] = 31, ["SetLk"] = 32, ["SetLkW"] = 33, ["Access"] = 34,
            ["Create"] = 35, ["Interrupt"] = 36, ["BMap"] = 37, ["Destroy"] = 38, ["Ioctl"] = 39,
            ["Poll"] = 40, ["NotifyReply"] = 41, ["BatchForget"] = 42, ["FAllocate"] = 43,
            ["ReadDirPlus"] = 44, ["Rename2"] = 45, ["LSeek"] = 46, ["CopyFileRange"] = 47,
            ["SetupMapping"] = 48, ["RemoveMapping"] = 49, ["SyncFs"] = 50, ["TmpFile"] = 51,
            ["StatX"] = 52, ["CopyFileRange64"] = 53,
            ["CuseInit"] = 4096,
            ["CuseInitBSwapReserved"] = 1048576,
            ["FuseInitBSwapReserved"] = 436207616,
        },

        // 8 and 9 are the two that CodeMax used to shadow. The kernel declares no upper bound here,
        // and neither does DeFUSE.
        [typeof(FuseNotifyCode)] = new()
        {
            ["Poll"] = 1, ["InvalInode"] = 2, ["InvalEntry"] = 3, ["Store"] = 4, ["Retrieve"] = 5,
            ["Delete"] = 6, ["Resend"] = 7, ["IncEpoch"] = 8, ["Prune"] = 9,
        },

        // Bits 0-31 travel in fuse_init_out.flags; 32-42 in flags2.
        [typeof(FuseInitFlags)] = new()
        {
            ["AsyncRead"] = 1UL << 0, ["PosixLocks"] = 1UL << 1, ["FileOps"] = 1UL << 2,
            ["AtomicOTrunc"] = 1UL << 3, ["ExportSupport"] = 1UL << 4, ["BigWrites"] = 1UL << 5,
            ["DontMask"] = 1UL << 6, ["SpliceWrite"] = 1UL << 7, ["SpliceMove"] = 1UL << 8,
            ["SpliceRead"] = 1UL << 9, ["FlockLocks"] = 1UL << 10, ["HasIoctlDir"] = 1UL << 11,
            ["AutoInvalData"] = 1UL << 12, ["DoReadDirPlus"] = 1UL << 13,
            ["ReadDirPlusAuto"] = 1UL << 14, ["AsyncDio"] = 1UL << 15,
            ["WritebackCache"] = 1UL << 16, ["NoOpenSupport"] = 1UL << 17,
            ["ParallelDirOps"] = 1UL << 18, ["HandleKillPriv"] = 1UL << 19,
            ["PosixAcl"] = 1UL << 20, ["AbortError"] = 1UL << 21, ["MaxPages"] = 1UL << 22,
            ["CacheSymlinks"] = 1UL << 23, ["NoOpenDirSupport"] = 1UL << 24,
            ["ExplicitInvalData"] = 1UL << 25, ["MapAlignment"] = 1UL << 26,
            ["Submounts"] = 1UL << 27, ["HandleKillPrivV2"] = 1UL << 28,
            ["SetXAttrExt"] = 1UL << 29, ["InitExt"] = 1UL << 30, ["InitReserved"] = 1UL << 31,
            ["SecurityCtx"] = 1UL << 32, ["HasInodeDax"] = 1UL << 33,
            ["CreateSuppGroup"] = 1UL << 34, ["HasExpireOnly"] = 1UL << 35,
            ["DirectIoAllowMmap"] = 1UL << 36, ["Passthrough"] = 1UL << 37,
            ["NoExportSupport"] = 1UL << 38, ["HasResend"] = 1UL << 39,
            ["AllowIdmap"] = 1UL << 40, ["OverIoUring"] = 1UL << 41,
            ["RequestTimeout"] = 1UL << 42,
        },

        // MaxNrSecCtx is a bound, not a usable extension type: types 0..31 are reserved for
        // fuse_secctx_header. It is the one genuinely kernel-defined bound-shaped member here.
        [typeof(FuseExtType)] = new()
        {
            ["MaxNrSecCtx"] = 31, ["Groups"] = 32,
        },

        [typeof(FuseSetAttrValid)] = new()
        {
            ["Mode"] = 1 << 0, ["Uid"] = 1 << 1, ["Gid"] = 1 << 2, ["Size"] = 1 << 3,
            ["ATime"] = 1 << 4, ["MTime"] = 1 << 5, ["Fh"] = 1 << 6, ["ATimeNow"] = 1 << 7,
            ["MTimeNow"] = 1 << 8, ["LockOwner"] = 1 << 9, ["CTime"] = 1 << 10,
            ["KillSuidGid"] = 1 << 11,
        },

        [typeof(FuseOpenOutFlags)] = new()
        {
            ["DirectIo"] = 1 << 0, ["KeepCache"] = 1 << 1, ["NonSeekable"] = 1 << 2,
            ["CacheDir"] = 1 << 3, ["Stream"] = 1 << 4, ["NoFlush"] = 1 << 5,
            ["ParallelDirectWrites"] = 1 << 6, ["Passthrough"] = 1 << 7,
        },

        [typeof(FuseOpenInFlags)] = new() { ["KillSuidGid"] = 1 << 0 },
        [typeof(FuseGetAttrFlags)] = new() { ["Fh"] = 1 << 0 },
        [typeof(FuseNotifyInvalEntryFlags)] = new() { ["ExpireOnly"] = 1 << 0 },
        [typeof(FuseAttrFlags)] = new() { ["Submount"] = 1 << 0, ["Dax"] = 1 << 1 },
        [typeof(FuseReleaseFlags)] = new() { ["Flush"] = 1 << 0, ["FlockUnlock"] = 1 << 1 },

        // Bit 0 is deliberately absent: the kernel defines only FUSE_READ_LOCKOWNER, at bit 1.
        [typeof(FuseReadFlags)] = new() { ["LockOwner"] = 1 << 1 },

        [typeof(FuseWriteFlags)] = new()
        {
            ["Cache"] = 1 << 0, ["LockOwner"] = 1 << 1, ["KillSuidGid"] = 1 << 2,
        },

        [typeof(FuseFSyncFlags)] = new() { ["FDataSync"] = 1 << 0 },
        [typeof(FuseLkFlags)] = new() { ["Flock"] = 1 << 0 },

        [typeof(FuseIoctlFlags)] = new()
        {
            ["Compat"] = 1 << 0, ["Unrestricted"] = 1 << 1, ["Retry"] = 1 << 2,
            ["Is32Bit"] = 1 << 3, ["Dir"] = 1 << 4, ["CompatX32"] = 1 << 5,
        },

        [typeof(FusePollFlags)] = new() { ["ScheduleNotify"] = 1 << 0 },

        // DT_* from dirent.h rather than fuse.h — fuse_dirent.type carries them verbatim.
        [typeof(FuseFileType)] = new()
        {
            ["Unknown"] = 0, ["Fifo"] = 1, ["CharDevice"] = 2, ["Directory"] = 4,
            ["BlockDevice"] = 6, ["RegularFile"] = 8, ["Symlink"] = 10, ["Socket"] = 12,
        },
    };

    public static TheoryData<Type> PinnedEnums
    {
        get
        {
            var data = new TheoryData<Type>();
            foreach (var type in KernelValues.Keys)
            {
                data.Add(type);
            }

            return data;
        }
    }

    /// <summary>
    /// Every declared member carries the kernel's value, and every kernel value is declared.
    /// </summary>
    /// <remarks>
    /// Both directions, in one assertion, because each catches a different mistake: a wrong value is
    /// a typo, a missing member is drift behind a new protocol revision, and an extra member is an
    /// invented constant that will be mistaken for a real one.
    /// </remarks>
    [Theory]
    [MemberData(nameof(PinnedEnums))]
    public void EnumMatchesTheKernel(Type type)
    {
        var expected = KernelValues[type];
        var isFlags = type.IsDefined(typeof(FlagsAttribute), inherit: false);

        var actual = Enum.GetNames(type)
            .Where(name => !(isFlags && name == FlagsIdiomMember))
            .ToDictionary(name => name, name => Convert.ToUInt64(Enum.Parse(type, name)));

        var extra = actual.Keys.Except(expected.Keys).Order().ToArray();
        var missing = expected.Keys.Except(actual.Keys).Order().ToArray();
        var wrong = actual
            .Where(member => expected.TryGetValue(member.Key, out var kernel) &&
                             kernel != member.Value)
            .Select(member => $"{member.Key} is {member.Value}, kernel says {expected[member.Key]}")
            .Order()
            .ToArray();

        Assert.True(extra.Length == 0,
            $"{type.Name} declares members the kernel does not define: {string.Join(", ", extra)}");
        Assert.True(missing.Length == 0,
            $"{type.Name} is missing kernel members: {string.Join(", ", missing)}");
        Assert.True(wrong.Length == 0,
            $"{type.Name} has wrong values: {string.Join("; ", wrong)}");
    }

    /// <summary>
    /// Every enum in the ABI namespace is pinned, so a new one cannot be added unverified.
    /// </summary>
    /// <remarks>The counterpart of <see cref="AbiLayoutTests.EveryAbiStructHasAPinnedSize"/>.</remarks>
    [Fact]
    public void EveryAbiEnumIsPinned()
    {
        var declared = typeof(FuseOpCode).Assembly.GetTypes()
            .Where(type => type.IsEnum && type.Namespace == "DeFUSE.Abi" && type.IsPublic)
            .ToArray();

        var unpinned = declared.Except(KernelValues.Keys).Select(type => type.Name).Order().ToArray();

        Assert.True(unpinned.Length == 0,
            $"These ABI enums have no pinned values: {string.Join(", ", unpinned)}");
    }
}
