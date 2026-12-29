namespace Shumway.Core;

/// <summary>ADR-071: the directory an engine resolves relative paths against.
///
/// <para>By default it is the process directory: a relative path goes to the
/// operating system as written and <c>working_directory/2</c> moves the whole
/// process. While an engine has a directory of its own it never reads or
/// changes the process directory: every relative path it resolves is made
/// absolute here first.</para>
///
/// <para>Shared by an engine and its activations, like the stream registry.
/// One engine runs one query at a time, so the directory needs no lock of
/// its own; the field is volatile for the host that reads it from another
/// thread.</para></summary>
public sealed class EngineDirectory
{
    // Null: the process directory. Otherwise absolute, in the host's form.
    private volatile string? _own;

    /// <summary>True when the engine has a directory of its own.</summary>
    public bool IsPerEngine => _own is not null;

    /// <summary>The current directory, absolute, in the host's form.</summary>
    public string Current => _own ?? Directory.GetCurrentDirectory();

    /// <summary>Gives the engine a directory of its own, starting at
    /// <paramref name="initial"/>, or where it stands now when null. A
    /// relative <paramref name="initial"/> is taken against the current
    /// directory. Throws <see cref="DirectoryNotFoundException"/> when it
    /// does not exist.</summary>
    public void UseOwn(string? initial)
    {
        string target = initial is null ? Current : FullPath(initial);
        if (!Directory.Exists(target))
            throw new DirectoryNotFoundException(initial ?? target);
        _own = target;
    }

    /// <summary>Back to the process directory: the engine's own is dropped.</summary>
    public void UseProcess() => _own = null;

    /// <summary>The path to hand to the operating system. With the process
    /// directory this is <paramref name="path"/> itself, so nothing a
    /// program can observe changes. With a directory of its own, a relative
    /// path comes back absolute; an absolute one, an empty one and the null
    /// device come back as they are.</summary>
    public string Resolve(string path)
    {
        string? own = _own;
        if (own is null || string.IsNullOrEmpty(path) || PrologPath.IsNullDevice(path))
            return path;
        return Absolute(path, own);
    }

    /// <summary><see cref="Path.GetFullPath(string)"/> against this
    /// directory: the absolute, normalised form of <paramref name="path"/>
    /// in either mode.</summary>
    public string FullPath(string path)
    {
        string? own = _own;
        if (own is null)
            return DriveInBrowser(path) ? path : Path.GetFullPath(path);
        return Absolute(path, own);
    }

    // ADR-044, amendment of 2026-11-26: in a browser a path with a drive is
    // absolute, and stays as written (PrologPath.IsRooted).
    private static bool DriveInBrowser(string path) =>
        OperatingSystem.IsBrowser() && PrologPath.HasDrive(path);

    /// <summary>Changes the directory. A relative <paramref name="directory"/>
    /// is taken against the current one. Throws
    /// <see cref="DirectoryNotFoundException"/> when it does not exist.</summary>
    public void Change(string directory)
    {
        string? own = _own;
        if (own is null)
        {
            Directory.SetCurrentDirectory(directory);
            return;
        }
        string target = Absolute(directory, own);
        if (!Directory.Exists(target))
            throw new DirectoryNotFoundException(directory);
        _own = target;
    }

    // ----- what a program may reach (ADR-010) -----

    private EngineAccess? _access;
    // Absolute, and null as in EngineAccess: every file.
    private string[]? _readRoots, _writeRoots;
    // Library directories the host added: always readable.
    private readonly List<string> _hostLibraries = new();

    /// <summary>What the programs of the engine may reach; null for everything
    /// the process may. Its roots are taken against the directory that is current
    /// when it is set.</summary>
    public EngineAccess? Access
    {
        get => _access;
        set
        {
            _readRoots = Roots(value?.ReadRoots);
            _writeRoots = Roots(value?.WriteRoots);
            _access = value;
        }
    }

    private string[]? Roots(IReadOnlyList<string>? given)
    {
        if (given is null) return null;
        var roots = new string[given.Count];
        for (int i = 0; i < roots.Length; i++) roots[i] = WithoutSeparator(FullPath(given[i]));
        return roots;
    }

    /// <summary>Limits the programs of a peer engine as <paramref name="other"/>'s are.</summary>
    public void LimitAs(EngineDirectory other)
    {
        _access = other._access;
        _readRoots = other._readRoots;
        _writeRoots = other._writeRoots;
        _hostLibraries.AddRange(other._hostLibraries);
    }

    /// <summary>A library directory the host added: a program may read it.</summary>
    public void AddHostLibrary(string directory) => _hostLibraries.Add(WithoutSeparator(FullPath(directory)));

    /// <summary>Whether a program may read <paramref name="path"/>.</summary>
    public bool MayRead(string path)
        => _readRoots is null || Allowed(path, _readRoots, _hostLibraries);

    /// <summary>Whether a program may create or change <paramref name="path"/>.</summary>
    public bool MayWrite(string path)
        => _writeRoots is null || Allowed(path, _writeRoots, null);

    private bool Allowed(string path, string[] roots, List<string>? more)
    {
        if (PrologPath.IsNullDevice(path)) return true;
        string full;
        try { full = FullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
        // A link in a root is followed to where it leads, which has to be in a
        // root too; one that goes round is refused.
        for (int links = 0; links < 40; links++)
        {
            string? root = RootOf(full, roots, more);
            if (root is null) return false;
            if (!TryFollowLink(full, root, out string? target)) return false;
            if (target is null) return true;
            full = target;
        }
        return false;
    }

    private static string? RootOf(string full, string[] roots, List<string>? more)
    {
        // A path the platform does not normalise (\\?\) keeps its "..".
        foreach (string part in full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            if (part == "..") return null;
        foreach (string root in roots)
            if (IsUnder(full, root)) return root;
        if (more is not null)
            foreach (string root in more)
                if (IsUnder(full, root)) return root;
        return null;
    }

    private static bool IsUnder(string full, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(root, comparison)
            && (full.Length == root.Length || IsSeparator(root[^1]) || IsSeparator(full[root.Length]));
    }

    private static bool IsSeparator(char c)
        => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;

    // Without the last separator, but for a volume's root.
    private static string WithoutSeparator(string directory)
        => directory.Length > (Path.GetPathRoot(directory)?.Length ?? 0) && IsSeparator(directory[^1])
            ? directory[..^1] : directory;

    // The first link between the root and the path, resolved in the path: null
    // for none. False when where it leads cannot be told.
    private static bool TryFollowLink(string full, string root, out string? target)
    {
        target = null;
        int at = root.Length;
        while (at < full.Length)
        {
            int next = at + 1;
            while (next < full.Length && !IsSeparator(full[next])) next++;
            string here = full[..next];
            at = next;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(here); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException) { return false; }
            if ((attributes & FileAttributes.ReparsePoint) == 0) continue;
#if NETFRAMEWORK
            return false;   // nothing in .NET Framework reads a link
#else
            FileSystemInfo link = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(here) : new FileInfo(here);
            try
            {
                // A reparse point that is not a link (a file kept in the cloud) leads nowhere else.
                if (link.ResolveLinkTarget(returnFinalTarget: false) is not { } leads) continue;
                target = Path.GetFullPath(leads.FullName + full[next..]);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
#endif
        }
        return true;
    }

    private static string Absolute(string path, string baseDirectory)
    {
        if (DriveInBrowser(path)) return path;
#if NETFRAMEWORK
        // No GetFullPath(path, basePath) on .NET Framework. Combine drops the
        // base for a rooted path, which is right for one with a volume and
        // wrong for one that only starts with a separator: that one is
        // relative to the base's volume.
        if (path.Length > 0 && (path[0] == '/' || path[0] == '\\')
            && !(path.Length > 1 && (path[1] == '/' || path[1] == '\\')))
        {
            string root = Path.GetPathRoot(baseDirectory) ?? "";
            return Path.GetFullPath(root + path.TrimStart('/', '\\'));
        }
        return Path.GetFullPath(Path.Combine(baseDirectory, path));
#else
        return Path.GetFullPath(path, baseDirectory);
#endif
    }
}
