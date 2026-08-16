namespace DeFUSE.Mount;

/// <summary>
/// Fluent builder for <see cref="MountOptions"/>.
/// </summary>
public sealed class MountOptionsBuilder
{
    private static readonly HashSet<MountOption> Parameterless =
    [
        MountOption.AllowOther,
        MountOption.AllowRoot,
        MountOption.AutoUnmount,
        MountOption.DefaultPermissions,
        MountOption.Dev,
        MountOption.NoDev,
        MountOption.Suid,
        MountOption.NoSuid,
        MountOption.Ro,
        MountOption.Rw,
        MountOption.Exec,
        MountOption.NoExec,
        MountOption.Atime,
        MountOption.NoAtime,
        MountOption.DirSync,
        MountOption.Sync,
        MountOption.Async,
    ];

    private readonly Dictionary<MountOption, string?> _options = new();

    /// <summary>Sets the source name shown in <c>mtab</c> and <c>mount</c> output.</summary>
    public MountOptionsBuilder WithFsName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _options[MountOption.FsName] = name;
        return this;
    }

    /// <summary>Sets the filesystem subtype shown in <c>mtab</c>.</summary>
    public MountOptionsBuilder WithSubType(string subType)
    {
        ArgumentException.ThrowIfNullOrEmpty(subType);
        _options[MountOption.SubType] = subType;
        return this;
    }

    /// <summary>Adds an option that takes no value.</summary>
    public MountOptionsBuilder Add(MountOption option)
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
    public MountOptionsBuilder AsReadOnly() => Add(MountOption.Ro);

    /// <summary>Allows users other than the one who mounted the filesystem to access it.</summary>
    public MountOptionsBuilder AllowAllUsers() => Add(MountOption.AllowOther);

    /// <summary>Has the kernel enforce permissions from the modes the filesystem reports.</summary>
    public MountOptionsBuilder WithDefaultPermissions() => Add(MountOption.DefaultPermissions);

    /// <summary>Produces the immutable option set.</summary>
    public MountOptions Build() => new(new Dictionary<MountOption, string?>(_options));
}
