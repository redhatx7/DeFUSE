using DeFUSE.Abi;
using DeFUSE.Interop;
using DeFUSE.Mount;
using Microsoft.Extensions.Logging;

namespace DeFUSE.Session;

/// <summary>
/// What a running session actually uses, after the mount and the running kernel have had their say.
/// </summary>
/// <remarks>
/// <see cref="FuseSessionOptions"/> belongs to the caller and is left exactly as they wrote it.
/// Two of the values a session needs are not theirs to state: the ACL is a property of the mount,
/// not of the session, and <see cref="MaxWrite"/> may have to come down because the kernel this
/// process is running on says so. Resolving both once, into an immutable record, keeps
/// "what was asked for" and "what is in force" from being the same mutable object.
/// </remarks>
/// <param name="MaxWrite">Largest WRITE payload to advertise, after clamping.</param>
/// <param name="Acl">Which callers to serve, derived from the mount options.</param>
/// <param name="OwnerUid">The effective uid this process mounted as.</param>
internal sealed record SessionSettings(uint MaxWrite, FuseSessionAcl Acl, uint OwnerUid)
{
    /// <summary>Size of one request buffer: the advertised <see cref="MaxWrite"/> plus headroom.</summary>
    public int RequestBufferSize => (int)MaxWrite + FuseProtocol.BufferHeaderSize;

    /// <summary>Resolves the caller's options against this machine and this mount.</summary>
    /// <param name="ownerUid">
    /// Overrides the mounting identity. Only tests pass this: it is the one input the ACL check
    /// compares against, so exercising a refusal against a real kernel means being able to own the
    /// mount as somebody else.
    /// </param>
    public static SessionSettings Resolve(FuseSessionOptions options, FuseSessionAcl acl,
        ILogger? logger, uint? ownerUid = null)
    {
        var maxWrite = options.MaxWrite;
        var ceiling = FuseSessionOptions.KernelMaxWriteCeiling;

        if (maxWrite > ceiling)
        {
            // Lowered rather than refused. The ceiling is a sysctl an administrator can change, so
            // validating the property against it would make code that is legal on one machine
            // throw on another; the kernel would clamp the request size anyway, and advertising a
            // max_write it will never honour only oversizes every buffer in the pool.
            logger?.LogInformation(
                "MaxWrite lowered from {Requested} to {Effective} bytes, the ceiling implied by " +
                "/proc/sys/fs/fuse/max_pages_limit on this kernel.",
                maxWrite, ceiling);

            maxWrite = ceiling;
        }

        return new SessionSettings(maxWrite, acl, ownerUid ?? LibC.GetEUid());
    }
}
