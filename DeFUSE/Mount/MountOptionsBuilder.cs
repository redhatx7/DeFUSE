namespace DeFUSE.Mount;

/// <summary>
/// Fluent builder for <see cref="FuseMountOptions"/>.
/// </summary>
public sealed class FuseMountOptionsBuilder
{
    private static readonly HashSet<FuseMountOption> Parameterless =
    [
        FuseMountOption.AllowOther,
        FuseMountOption.AllowRoot,
        FuseMountOption.AutoUnmount,
        FuseMountOption.DefaultPermissions,
        FuseMountOption.Dev,
        FuseMountOption.NoDev,
        FuseMountOption.Suid,
        FuseMountOption.NoSuid,
        FuseMountOption.Ro,
        FuseMountOption.Rw,
        FuseMountOption.Exec,
        FuseMountOption.NoExec,
        FuseMountOption.Atime,
        FuseMountOption.NoAtime,
        FuseMountOption.DirSync,
        FuseMountOption.Sync,
        FuseMountOption.Async,
    ];

    private readonly Dictionary<FuseMountOption, string?> _options = new();

    /// <summary>Sets the source name shown in <c>mtab</c> and <c>mount</c> output.</summary>
    public FuseMountOptionsBuilder WithFsName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _options[FuseMountOption.FsName] = name;
        return this;
    }

    /// <summary>Sets the filesystem subtype shown in <c>mtab</c>.</summary>
    public FuseMountOptionsBuilder WithSubType(string subType)
    {
        ArgumentException.ThrowIfNullOrEmpty(subType);
        _options[FuseMountOption.SubType] = subType;
        return this;
    }

    /// <summary>Adds an option that takes no value.</summary>
    public FuseMountOptionsBuilder Add(FuseMountOption option)
    {
        if (!Parameterless.Contains(option))
        {
            throw new ArgumentException(
                $"Mount option {option} takes a value; use the dedicated method for it.",
                nameof(option));
        }

        _options[option] = null;
        return this;
    }

    /// <summary>Mounts read-only.</summary>
    public FuseMountOptionsBuilder AsReadOnly() => Add(FuseMountOption.Ro);

    /// <summary>Allows users other than the one who mounted the filesystem to access it.</summary>
    public FuseMountOptionsBuilder AllowAllUsers() => Add(FuseMountOption.AllowOther);

    /// <summary>Allows root, in addition to the user who mounted the filesystem.</summary>
    /// <remarks>See <see cref="FuseMountOption.AllowRoot"/> for why this needs DeFUSE's cooperation.</remarks>
    public FuseMountOptionsBuilder AllowRootAndOwner() => Add(FuseMountOption.AllowRoot);

    /// <summary>Has the kernel enforce permissions from the modes the filesystem reports.</summary>
    public FuseMountOptionsBuilder WithDefaultPermissions() => Add(FuseMountOption.DefaultPermissions);

    /// <summary>Produces the immutable option set.</summary>
    public FuseMountOptions Build() => new(new Dictionary<FuseMountOption, string?>(_options));
}
