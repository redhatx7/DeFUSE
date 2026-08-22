using DeFUSE.Mount;

namespace DeFUSE.Tests;

public class MountOptionsTests
{
    [Fact]
    public void RendersParameterlessOptionsAsBareNames()
    {
        var arguments = FuseMountOptions.Create().AllowAllUsers().Build().ToArgumentArray();

        Assert.Equal(["-o", "allow_other"], arguments);
    }

    [Fact]
    public void RendersValuedOptionsAsKeyEqualsValue()
    {
        var arguments = FuseMountOptions.Create().WithFsName("hellofs").Build().ToArgumentArray();

        Assert.Equal(["-o", "fsname=hellofs"], arguments);
    }

    [Fact]
    public void PairsEveryOptionWithItsOwnDashO()
    {
        var arguments = FuseMountOptions.Create()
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
        var arguments = FuseMountOptions.Create().AsReadOnly().Build().ToArgumentArray();

        Assert.Equal("-o", arguments[0]);
    }

    [Fact]
    public void RejectsAValuedOptionPassedToTheParameterlessOverload()
    {
        var builder = FuseMountOptions.Create();

        Assert.Throws<ArgumentException>(() => builder.Add(FuseMountOption.FsName));
        Assert.Throws<ArgumentException>(() => builder.Add(FuseMountOption.SubType));
    }

    [Fact]
    public void DefaultOptionsRenderToAnEmptyArgumentTail() =>
        Assert.Empty(FuseMountOptions.Default.ToArgumentArray());

    [Fact]
    public void ReportsWhichOptionsWereSet()
    {
        var options = FuseMountOptions.Create().WithSubType("defuse").AsReadOnly().Build();

        Assert.True(options.Has(FuseMountOption.SubType));
        Assert.True(options.Has(FuseMountOption.Ro));
        Assert.False(options.Has(FuseMountOption.AllowOther));
        Assert.Equal("defuse", options.GetValue(FuseMountOption.SubType));
        Assert.Null(options.GetValue(FuseMountOption.AllowOther));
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
        foreach (var option in Enum.GetValues<FuseMountOption>())
        {
            var name = FuseMountOptions.ToOptionName(option);

            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.Matches("^[a-z_]+$", name);
        }
    }

    [Fact]
    public void MountOptionNamesAreUnique()
    {
        var names = Enum.GetValues<FuseMountOption>().Select(FuseMountOptions.ToOptionName).ToArray();

        Assert.Equal(names.Length, names.Distinct().Count());
    }
}
