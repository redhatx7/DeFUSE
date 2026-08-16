using System.Runtime.InteropServices;
using System.Text;

namespace DeFUSE.Interop;

/// <summary>
/// Kernel-side view of libfuse's <c>struct fuse_args</c>.
/// </summary>
/// <remarks>
/// <c>char **argv</c> is a vector of 8-bit C strings, so the C# field is <c>byte**</c> — C#'s
/// <c>char</c> is 16-bit and would misdescribe the pointee.
/// <para>
/// <see cref="Allocated"/> stays 0, which tells libfuse it does not own this memory and must not
/// free it. Ownership stays with <see cref="NativeArgv"/>.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FuseArgs
{
    public int Argc;
    public byte** Argv;
    public int Allocated;
}

/// <summary>
/// Owns the unmanaged <c>argv</c> vector handed to <c>fuse_session_new</c>.
/// </summary>
/// <remarks>
/// libfuse runs the vector through <c>fuse_opt_parse</c>, which — exactly like a C
/// <c>main()</c> — treats <c>argv[0]</c> as the program name and starts parsing at
/// <c>argv[1]</c>. A vector that begins with an actual option therefore loses that option and
/// misparses everything after it, so a program name is always inserted first.
/// <para>
/// <c>fuse_opt_parse</c> also overwrites the caller's <see cref="FuseArgs"/> in place with its own
/// freshly allocated copy. That is harmless: this type keeps its own record of what it allocated
/// and frees exactly that.
/// </para>
/// </remarks>
internal sealed unsafe class NativeArgv : IDisposable
{
    private readonly byte** _argv;
    private readonly int _argc;
    private bool _disposed;

    /// <summary>
    /// Builds an unmanaged argv from <paramref name="programName"/> followed by
    /// <paramref name="arguments"/>.
    /// </summary>
    public NativeArgv(string programName, IReadOnlyList<string> arguments)
    {
        ArgumentException.ThrowIfNullOrEmpty(programName);
        ArgumentNullException.ThrowIfNull(arguments);

        _argc = arguments.Count + 1;
        _argv = (byte**)NativeMemory.Alloc((nuint)_argc, (nuint)sizeof(byte*));

        // Zero first, so a failure partway through still leaves Dispose with a coherent vector.
        for (var i = 0; i < _argc; i++)
        {
            _argv[i] = null;
        }

        try
        {
            _argv[0] = AllocUtf8(programName);
            for (var i = 0; i < arguments.Count; i++)
            {
                _argv[i + 1] = AllocUtf8(arguments[i]);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Builds the <c>struct fuse_args</c> to pass by pointer to libfuse.</summary>
    public FuseArgs ToFuseArgs() => new() { Argc = _argc, Argv = _argv, Allocated = 0 };

    private static byte* AllocUtf8(string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        var buffer = (byte*)NativeMemory.Alloc((nuint)byteCount + 1);
        var written = Encoding.UTF8.GetBytes(value, new Span<byte>(buffer, byteCount));
        buffer[written] = 0;
        return buffer;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_argv is null)
        {
            return;
        }

        for (var i = 0; i < _argc; i++)
        {
            if (_argv[i] is not null)
            {
                NativeMemory.Free(_argv[i]);
            }
        }

        NativeMemory.Free(_argv);
    }
}
