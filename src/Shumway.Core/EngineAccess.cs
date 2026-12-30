namespace Shumway.Core;

/// <summary>What the programs of an engine may reach outside it (ADR-010). An
/// engine with none set gives a program every right the process has. What is
/// refused raises <c>permission_error</c>.
///
/// <para>It limits the program: its text, its goals and the libraries it loads.
/// The host's own code is not limited, nor are the foreign predicates it
/// registers. A file the host itself loads is read wherever it is, but a file
/// that one names is read only under <see cref="ReadRoots"/> or a library
/// directory the host added.</para></summary>
public sealed class EngineAccess
{
    /// <summary>The directories whose files a program may read, everything under
    /// each one included. Null for every file, empty for none.</summary>
    public IReadOnlyList<string>? ReadRoots { get; init; }

    /// <summary>The directories whose files a program may create, change and
    /// delete. Null for every file, empty for none. It does not let a program
    /// read them.</summary>
    public IReadOnlyList<string>? WriteRoots { get; init; }

    /// <summary>Whether a program may open sockets and download files.</summary>
    public bool Network { get; init; } = true;

    /// <summary>Whether a program may start other programs and signal them.</summary>
    public bool Processes { get; init; } = true;

    /// <summary>Whether a program may read the environment variables.</summary>
    public bool Environment { get; init; } = true;

    /// <summary>Whether a program may bring native code: embedded C, a native
    /// library, or the .NET assembly of a bundle's foreign predicates.</summary>
    public bool NativeCode { get; init; } = true;

    /// <summary>Nothing outside the engine.</summary>
    public static EngineAccess None { get; } = new()
    {
        ReadRoots = System.Array.Empty<string>(),
        WriteRoots = System.Array.Empty<string>(),
        Network = false,
        Processes = false,
        Environment = false,
        NativeCode = false,
    };
}

/// <summary>What a builtin does with a path a program gave.</summary>
public enum FileUse
{
    /// <summary>Opens it to read.</summary>
    Read,
    /// <summary>Opens it to write.</summary>
    Write,
    /// <summary>Asks about it, or lists it.</summary>
    Look,
    /// <summary>Creates, moves or deletes it.</summary>
    Change,
}
