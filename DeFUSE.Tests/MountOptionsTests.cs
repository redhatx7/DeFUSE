using DeFUSE.Mount;

namespace DeFUSE.Tests;

public class MountOptionsTests
{
    [Fact]
    public void RendersParameterlessOptionsAsBareNames()
    {
        var arguments = MountOptions.Create().AllowAllUsers().Build().ToArgumentArray();

        Assert.Equal(["-o", "allow_other"], arguments);
    }

    [Fact]
    public void RendersValuedOptionsAsKeyEqualsValue()
    {
        var arguments = MountOptions.Create().WithFsName("hellofs").Build().ToArgumentArray();

        Assert.Equal(["-o", "fsname=hellofs"], arguments);
    }

    [Fact]
    public void PairsEveryOptionWithItsOwnDashO()
    {
        var arguments = MountOptions.Create()
            .WithFsName("demo")
            .AsReadOnly()
            .Build()
            .ToArgumentArray();

        Assert.Equal(4, arguments.Length);
        Assert.Equal(2, arguments.Count(a => a == "-o"));
        Assert.Contains("fsname=demo", arguments);
        Assert.Contains("ro", arguments);
    }

    /// <summary>
    /// The rendered array is the argument tail only. The program name that libfuse's option parser
    /// skips is prepended when the native vector is built, not here.
    /// </summary>
    [Fact]
    public void DoesNotIncludeAProgramName()
    {
        var arguments = MountOptions.Create().AsReadOnly().Build().ToArgumentArray();

        Assert.Equal("-o", arguments[0]);
    }

    [Fact]
    public void RejectsAValuedOptionPassedToTheParameterlessOverload()
    {
        var builder = MountOptions.Create();

        Assert.Throws<ArgumentException>(() => builder.Add(MountOption.FsName));
        Assert.Throws<ArgumentException>(() => builder.Add(MountOption.SubType));
    }

    [Fact]
    public void DefaultOptionsRenderToAnEmptyArgumentTail() =>
        Assert.Empty(MountOptions.Default.ToArgumentArray());

    [Fact]
    public void ReportsWhichOptionsWereSet()
    {
        var options = MountOptions.Create().WithSubType("defuse").AsReadOnly().Build();

        Assert.True(options.Has(MountOption.SubType));
        Assert.True(options.Has(MountOption.Ro));
        Assert.False(options.Has(MountOption.AllowOther));
        Assert.Equal("defuse", options.GetValue(MountOption.SubType));
        Assert.Null(options.GetValue(MountOption.AllowOther));
    }

    /// <summary>
    /// Every enum member must map to a real kernel option name.
    /// </summary>
    /// <remarks>
    /// The previous enum ended with a stray <c>e</c>, left behind by a mistyped comment
    /// terminator (<c>*/e</c>). C# accepted it as a member and it built without a warning, so a
    /// bogus option sat in the public API undetected. Enumerating the members catches that class
    /// of mistake immediately.
    /// </remarks>
    [Fact]
    public void EveryMountOptionMapsToAKernelName()
    {
        foreach (var option in Enum.GetValues<MountOption>())
        {
            var name = MountOptions.ToOptionName(option);

            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.Matches("^[a-z_]+$", name);
        }
    }

    [Fact]
    public void MountOptionNamesAreUnique()
    {
        var names = Enum.GetValues<MountOption>().Select(MountOptions.ToOptionName).ToArray();

        Assert.Equal(names.Length, names.Distinct().Count());
    }
}
