namespace DeFUSE.Mount;

/// <summary>
/// A resolved set of mount options, ready to hand to libfuse.
/// </summary>
public sealed class FuseMountOptions
{
    private readonly IReadOnlyDictionary<FuseMountOption, string?> _options;

    internal FuseMountOptions(IReadOnlyDictionary<FuseMountOption, string?> options) => _options = options;

    /// <summary>An empty option set.</summary>
    public static FuseMountOptions Default { get; } =
        new(new Dictionary<FuseMountOption, string?>());

    /// <summary>Starts building an option set.</summary>
    public static FuseMountOptionsBuilder Create() => new();

    /// <summary>True when <paramref name="option"/> was set.</summary>
    public bool Has(FuseMountOption option) => _options.ContainsKey(option);

    /// <summary>
    /// Which callers a session serving this mount will answer.
    /// </summary>
    /// <remarks>
    /// <see cref="FuseMountOption.AllowOther"/> wins over <see cref="FuseMountOption.AllowRoot"/> when both
    /// are set, because it is the wider of the two and the kernel has already been told as much:
    /// libfuse turns <c>allow_root</c> into <c>allow_other</c> either way, so the only difference
    /// left is the restriction DeFUSE applies on top, and asking for unrestricted access should
    /// not be narrowed by a second option that asks for less.
    /// </remarks>
    public FuseSessionAcl Acl =>
        Has(FuseMountOption.AllowOther) ? FuseSessionAcl.All
        : Has(FuseMountOption.AllowRoot) ? FuseSessionAcl.RootAndOwner
        : FuseSessionAcl.Owner;

    /// <summary>
    /// Recovers the ACL from a rendered argument tail.
    /// </summary>
    /// <remarks>
    /// <see cref="FuseMounter"/> also accepts a raw <c>string[]</c> for options this library does
    /// not model, so the ACL has to be readable from the vector itself rather than only from a
    /// <see cref="FuseMountOptions"/> instance — otherwise that overload would silently mount wide open
    /// with owner-only enforcement, or the reverse. Both spellings <c>fuse_opt_parse</c> accepts
    /// are handled: <c>-o name</c> as two arguments, <c>-oname</c> as one, and either carrying a
    /// comma-separated list.
    /// </remarks>
    internal static FuseSessionAcl ResolveAcl(IReadOnlyList<string> arguments)
    {
        var acl = FuseSessionAcl.Owner;

        for (var i = 0; i < arguments.Count; i++)
        {
            var argument = arguments[i];
            string list;

            if (argument == "-o")
            {
                if (++i >= arguments.Count)
                {
                    break;
                }

                list = arguments[i];
            }
            else if (argument.StartsWith("-o", StringComparison.Ordinal))
            {
                list = argument[2..];
            }
            else
            {
                continue;
            }

            foreach (var entry in list.Split(','))
            {
                // A valued option is `name=value`; only the name identifies it.
                var name = entry.Split('=', 2)[0].Trim();

                if (name == ToOptionName(FuseMountOption.AllowOther))
                {
                    return FuseSessionAcl.All;
                }

                if (name == ToOptionName(FuseMountOption.AllowRoot))
                {
                    acl = FuseSessionAcl.RootAndOwner;
                }
            }
        }

        return acl;
    }

    /// <summary>The value of a parameterised option, or null when it was not set.</summary>
    public string? GetValue(FuseMountOption option) =>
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
    internal static string ToOptionName(FuseMountOption option) => option switch
    {
        FuseMountOption.FsName => "fsname",
        FuseMountOption.SubType => "subtype",
        FuseMountOption.AllowOther => "allow_other",
        FuseMountOption.AllowRoot => "allow_root",
        FuseMountOption.AutoUnmount => "auto_unmount",
        FuseMountOption.DefaultPermissions => "default_permissions",
        FuseMountOption.Dev => "dev",
        FuseMountOption.NoDev => "nodev",
        FuseMountOption.Suid => "suid",
        FuseMountOption.NoSuid => "nosuid",
        FuseMountOption.Ro => "ro",
        FuseMountOption.Rw => "rw",
        FuseMountOption.Exec => "exec",
        FuseMountOption.NoExec => "noexec",
        FuseMountOption.Atime => "atime",
        FuseMountOption.NoAtime => "noatime",
        FuseMountOption.DirSync => "dirsync",
        FuseMountOption.Sync => "sync",
        FuseMountOption.Async => "async",
        _ => throw new ArgumentOutOfRangeException(nameof(option), option,
            "Unsupported mount option."),
    };
}
