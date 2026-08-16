namespace DeFUSE.Mount;

/// <summary>
/// A resolved set of mount options, ready to hand to libfuse.
/// </summary>
public sealed class MountOptions
{
    private readonly IReadOnlyDictionary<MountOption, string?> _options;

    internal MountOptions(IReadOnlyDictionary<MountOption, string?> options) => _options = options;

    /// <summary>An empty option set.</summary>
    public static MountOptions Default { get; } =
        new(new Dictionary<MountOption, string?>());

    /// <summary>Starts building an option set.</summary>
    public static MountOptionsBuilder Create() => new();

    /// <summary>True when <paramref name="option"/> was set.</summary>
    public bool Has(MountOption option) => _options.ContainsKey(option);

    /// <summary>The value of a parameterised option, or null when it was not set.</summary>
    public string? GetValue(MountOption option) =>
        _options.TryGetValue(option, out var value) ? value : null;

    /// <summary>
    /// Renders the options as the <c>-o key[=value]</c> pairs libfuse's option parser expects.
    /// </summary>
    /// <remarks>
    /// This is the argument <i>tail</i> only. The program name that must occupy <c>argv[0]</c> is
    /// prepended when the native vector is built, because libfuse skips <c>argv[0]</c> exactly the
    /// way a C <c>main()</c> does.
    /// </remarks>
    public string[] ToArgumentArray()
    {
        var arguments = new List<string>(_options.Count * 2);

        foreach (var (option, value) in _options)
        {
            arguments.Add("-o");
            arguments.Add(string.IsNullOrEmpty(value)
                ? ToOptionName(option)
                : $"{ToOptionName(option)}={value}");
        }

        return arguments.ToArray();
    }

    /// <summary>Maps an option to the name the kernel and libfuse use for it.</summary>
    internal static string ToOptionName(MountOption option) => option switch
    {
        MountOption.FsName => "fsname",
        MountOption.SubType => "subtype",
        MountOption.AllowOther => "allow_other",
        MountOption.AllowRoot => "allow_root",
        MountOption.AutoUnmount => "auto_unmount",
        MountOption.DefaultPermissions => "default_permissions",
        MountOption.Dev => "dev",
        MountOption.NoDev => "nodev",
        MountOption.Suid => "suid",
        MountOption.NoSuid => "nosuid",
        MountOption.Ro => "ro",
        MountOption.Rw => "rw",
        MountOption.Exec => "exec",
        MountOption.NoExec => "noexec",
        MountOption.Atime => "atime",
        MountOption.NoAtime => "noatime",
        MountOption.DirSync => "dirsync",
        MountOption.Sync => "sync",
        MountOption.Async => "async",
        _ => throw new ArgumentOutOfRangeException(nameof(option), option,
            "Unsupported mount option."),
    };
}
