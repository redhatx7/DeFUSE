using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DeFUSE.Abi;

namespace DeFUSE.Tests;

/// <summary>
/// Locks the ABI layer to the kernel's own struct layout.
/// </summary>
/// <remarks>
/// These structs are reinterpreted directly over bytes read from and written to
/// <c>/dev/fuse</c>. A wrong field width or a dropped padding member does not fail to compile and
/// does not throw — it silently corrupts every message of that type. Size is the cheapest property
/// that catches essentially all such drift, so it is asserted explicitly.
/// <para>
/// The expected values are not hand-derived: they were produced by compiling <c>sizeof</c> against
/// <c>/usr/include/linux/fuse.h</c> at protocol 7.45 on x86-64.
/// </para>
/// </remarks>
public class AbiLayoutTests
{
    /// <summary>Struct sizes as reported by the C compiler for the kernel's own definitions.</summary>
    public static TheoryData<Type, int> KernelSizes => new()
    {
        { typeof(FuseInHeader), 40 },
        { typeof(FuseOutHeader), 16 },
        { typeof(FuseAttr), 88 },
        { typeof(FuseEntryOut), 128 },
        { typeof(FuseAttrOut), 104 },
        { typeof(FuseInitIn), 64 },
        { typeof(FuseInitOut), 64 },
        { typeof(FuseOpenIn), 8 },
        { typeof(FuseOpenOut), 16 },
        { typeof(FuseKStatFs), 80 },
        { typeof(FuseStatFsOut), 80 },
        { typeof(FuseReadIn), 40 },
        { typeof(FuseWriteIn), 40 },
        { typeof(FuseWriteOut), 8 },
        { typeof(FuseGetAttrIn), 16 },
        { typeof(FuseReleaseIn), 24 },
        { typeof(FuseFlushIn), 24 },
        { typeof(FuseSetAttrIn), 88 },
        { typeof(FuseForgetIn), 8 },
        { typeof(FuseForgetOne), 16 },
        { typeof(FuseBatchForgetIn), 8 },
        { typeof(FuseAccessIn), 8 },
        { typeof(FuseLkIn), 48 },
        { typeof(FuseLkOut), 24 },
        { typeof(FuseFileLock), 24 },
        { typeof(FuseGetXAttrIn), 8 },
        { typeof(FuseGetXAttrOut), 8 },
        { typeof(FuseSetXAttrIn), 16 },
        { typeof(FuseLSeekIn), 24 },
        { typeof(FuseLSeekOut), 8 },
        { typeof(FuseCreateIn), 16 },
        { typeof(FuseMkDirIn), 8 },
        { typeof(FuseMkNodIn), 16 },
        { typeof(FuseRenameIn), 8 },
        { typeof(FuseRename2In), 16 },
        { typeof(FuseLinkIn), 8 },
        { typeof(FuseFSyncIn), 16 },
        { typeof(FuseInterruptIn), 8 },
        { typeof(FuseBMapIn), 16 },
        { typeof(FuseBMapOut), 8 },
        { typeof(FuseIoctlIn), 32 },
        { typeof(FuseIoctlOut), 16 },
        { typeof(FuseIoctlIovec), 16 },
        { typeof(FusePollIn), 24 },
        { typeof(FusePollOut), 8 },
        { typeof(FuseFAllocateIn), 32 },
        { typeof(FuseCopyFileRangeIn), 56 },
        { typeof(FuseStatX), 256 },
        { typeof(FuseStatXIn), 24 },
        { typeof(FuseStatXOut), 288 },
        { typeof(FuseSxTime), 16 },
        { typeof(CuseInitIn), 16 },
        { typeof(CuseInitOut), 72 },
        { typeof(FuseNotifyInvalInodeOut), 24 },
        { typeof(FuseNotifyInvalEntryOut), 16 },
        { typeof(FuseNotifyDeleteOut), 24 },
        { typeof(FuseNotifyStoreOut), 24 },
        { typeof(FuseNotifyRetrieveOut), 32 },
        { typeof(FuseNotifyRetrieveIn), 40 },
        { typeof(FuseNotifyPollWakeupOut), 8 },
        { typeof(FuseNotifyPruneOut), 16 },
        { typeof(FuseCopyFileRangeOut), 8 },
        { typeof(FuseBackingMap), 16 },
        { typeof(FuseSyncFsIn), 8 },
        { typeof(FuseSecCtx), 8 },
        { typeof(FuseSecCtxHeader), 8 },
        { typeof(FuseExtHeader), 8 },
        { typeof(FuseSetupMappingIn), 40 },
        { typeof(FuseRemoveMappingIn), 4 },
        { typeof(FuseRemoveMappingOne), 16 },

        // Not a whole kernel struct: the fixed prefix of fuse_dirent, up to its flexible array
        // member. Its size is FUSE_NAME_OFFSET.
        { typeof(FuseDirentHeader), 24 },
    };

    [Theory]
    [MemberData(nameof(KernelSizes))]
    public void StructSizeMatchesKernel(Type type, int expectedSize) =>
        Assert.Equal(expectedSize, UnsafeSizeOf(type));

    [Fact]
    public void DirentNameOffsetMatchesKernel() =>
        Assert.Equal(24, FuseProtocol.DirentNameOffset);

    /// <summary>
    /// No ABI struct may contain a managed reference.
    /// </summary>
    /// <remarks>
    /// This is the guard that would have caught the two structs that used to model flexible array
    /// members as <c>char[]</c> and <c>uint[]</c>. A managed array field cannot be reinterpreted
    /// over wire bytes at all, but nothing about it fails to compile.
    /// </remarks>
    [Theory]
    [MemberData(nameof(AbiStructs))]
    public void AbiStructContainsNoManagedReferences(Type type) =>
        Assert.False(ContainsReferences(type),
            $"{type.Name} contains a managed reference and cannot be a wire-format struct.");

    /// <summary>
    /// The runtime layout and the marshalled layout must agree, so that reinterpreting a struct
    /// and marshalling it produce the same bytes.
    /// </summary>
    [Theory]
    [MemberData(nameof(AbiStructs))]
    public void RuntimeAndMarshalledSizesAgree(Type type) =>
        Assert.Equal(Marshal.SizeOf(type), UnsafeSizeOf(type));

    /// <summary>
    /// Every value type declared in the ABI namespace, discovered by reflection.
    /// </summary>
    /// <remarks>
    /// Nested and compiler-generated types are excluded: each <c>fixed</c> buffer field produces a
    /// synthetic <c>&lt;Name&gt;e__FixedBuffer</c> struct nested inside its declaring type. Those
    /// are an implementation detail of the field, not wire-format types of their own.
    /// </remarks>
    public static TheoryData<Type> AbiStructs
    {
        get
        {
            var data = new TheoryData<Type>();

            foreach (var type in typeof(FuseInHeader).Assembly.GetTypes())
            {
                if (type is { IsValueType: true, IsEnum: false, IsGenericType: false, IsNested: false } &&
                    type.Namespace == "DeFUSE.Abi" &&
                    !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
                {
                    data.Add(type);
                }
            }

            return data;
        }
    }

    /// <summary>Every ABI struct is covered by the explicit size table.</summary>
    [Fact]
    public void EveryAbiStructHasAPinnedSize()
    {
        var pinned = KernelSizes.Select(row => (Type)row[0]).ToHashSet();
        var declared = AbiStructs.Select(row => (Type)row[0]).ToHashSet();

        var missing = declared.Except(pinned).Select(t => t.Name).Order().ToArray();

        Assert.True(missing.Length == 0,
            $"These ABI structs have no pinned size: {string.Join(", ", missing)}");
    }

    private static int UnsafeSizeOf(Type type) =>
        (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf), BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(type)
            .Invoke(null, null)!;

    private static bool ContainsReferences(Type type) =>
        (bool)typeof(RuntimeHelpers)
            .GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences),
                BindingFlags.Public | BindingFlags.Static)!
            .MakeGenericMethod(type)
            .Invoke(null, null)!;
}
