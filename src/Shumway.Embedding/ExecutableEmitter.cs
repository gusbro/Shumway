using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;

namespace Shumway.Embedding;

/// <summary>Outcome of one
/// <see cref="ExecutableEmitter.Emit"/> call.</summary>
public sealed class ExecutableEmitResult
{
    public bool Success { get; }
    public string? OutputPath { get; }
    public IReadOnlyList<LinkDiagnostic> Diagnostics { get; }

    public ExecutableEmitResult(bool success, string? outputPath,
        IReadOnlyList<LinkDiagnostic> diagnostics)
    {
        Success = success;
        OutputPath = outputPath;
        Diagnostics = diagnostics;
    }
}

/// <summary>Self-contained vs framework-dependent. Affects only the
/// final exe size and whether the .NET runtime must be installed on
/// the target machine.</summary>
public enum ExecutableDeploymentMode
{
    /// <summary>Default. Single-file exe (~5-10 MB) that requires
    /// the .NET 10 runtime to be installed on the target machine.</summary>
    FrameworkDependent,

    /// <summary>Single-file exe (~70 MB) with the entire .NET
    /// runtime baked in. Runs on a machine that has no .NET
    /// installed at all.</summary>
    SelfContained,
}

/// <summary>
/// Produces a single-file native-platform
/// executable that loads an embedded <see cref="Bundle"/> and runs
/// a user-supplied goal at startup, then exits.
///
/// <para>Mechanism: this stage shells out to <c>dotnet publish</c>
/// with <c>PublishSingleFile=true</c>. Internally <c>dotnet publish</c>
/// uses Roslyn — so a "Roslyn-based" build, just orchestrated by the
/// SDK rather than via the in-process compiler APIs. The build
/// machine must have the .NET 10 SDK installed (which it does
/// already, since it's running this very tool).</para>
///
/// <para>The generated wrapper:</para>
/// <list type="number">
/// <item>Embeds the bundle bytes as a <c>bundle.shum</c> manifest
/// resource.</item>
/// <item>On <c>Main</c>: news up a <see cref="PrologEngine"/>, calls
/// <see cref="PrologEngine.LoadBundle(Bundle)"/>, runs the goal via
/// <see cref="PrologEngine.Query"/>.</item>
/// <item>Exits with <c>0</c> on success, <c>1</c> on failure, <c>2</c>
/// on an uncaught Prolog exception or unexpected host error.</item>
/// </list>
/// </summary>
public static partial class ExecutableEmitter
{
    // TryValidateGoal / TryCollectGoalRefs live in ExecutableEmitter.GoalRefs.cs
    // (compiled for net48 too; this file is net10-only).

    /// <summary>Builds a single-file executable that, on launch,
    /// loads <paramref name="bundleBytes"/> and runs
    /// <paramref name="goal"/>. <paramref name="outputPath"/> is the
    /// final path of the produced binary (typically <c>app</c> on
    /// Linux/macOS, <c>app.exe</c> on Windows — the OS-appropriate
    /// suffix is appended if absent).</summary>
    public static ExecutableEmitResult Emit(
        byte[] bundleBytes,
        string goal,
        string outputPath,
        ExecutableDeploymentMode mode = ExecutableDeploymentMode.FrameworkDependent,
        TextWriter? verboseOut = null,
        IReadOnlyList<string>? foreignDllPaths = null,
        IReadOnlyList<string>? nativeDllPaths = null,
        bool debug = false,
        bool debugWait = false,
        int? dapPort = null)
    {
        ArgumentNullException.ThrowIfNull(bundleBytes);
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(outputPath);

        var diagnostics = new List<LinkDiagnostic>();
        if (!TryValidateGoal(goal, out string normalisedGoal, out _, out string? validateError))
        {
            diagnostics.Add(new LinkDiagnostic(LinkSeverity.Error,
                "invalid_goal", validateError!));
            return new ExecutableEmitResult(false, null, diagnostics);
        }

        // ADR-035 — a debuggable executable can only show source it carries: at startup it
        // materialises each module's embedded source to a file the debugger opens. If the
        // bundle is source-stripped (inputs compiled --release, or a --strip link) there is
        // nothing to open, so fail loudly at link time rather than ship an undebuggable
        // "debug" exe. At least one non-prelude module must carry source.
        if (debug)
        {
            Bundle inspected;
            try { inspected = BundleReader.FromBytes(bundleBytes); }
            catch (Exception ex)
            {
                diagnostics.Add(new LinkDiagnostic(LinkSeverity.Error,
                    "debug_bundle_unreadable",
                    "cannot inspect the bundle for --debug: " + ex.Message));
                return new ExecutableEmitResult(false, null, diagnostics);
            }
            // Debuggable code is what a debugger stops in, and the text is what it
            // shows: a module with only one of them cannot be debugged.
            bool anyDebuggable = false;
            foreach (var e in inspected.Entries)
            {
                if (e.ModuleName == Prelude.ModuleName) continue;
                if (string.IsNullOrEmpty(e.Source) || e.CompiledBytecode is not { Length: > 0 } code)
                    continue;
                bool debuggable = false;
                try
                {
                    foreach (var pred in CompiledModuleCodec.Decode(code).Predicates)
                        if (pred.IsDebuggable) { debuggable = true; break; }
                }
                catch (Exception) { /* undecodable: not debuggable code */ }
                if (debuggable) { anyDebuggable = true; break; }
            }
            if (!anyDebuggable)
            {
                diagnostics.Add(new LinkDiagnostic(LinkSeverity.Error,
                    "debug_no_source",
                    "--debug requires a module compiled debuggable that carries its source, "
                    + "and the bundle has none. Compile the inputs with `shumway-compile --debug` "
                    + "(a release object, with or without --with-source, has no code to stop in) "
                    + "and link without --strip, so the executable can materialise the source "
                    + "the debugger opens."));
                return new ExecutableEmitResult(false, null, diagnostics);
            }
        }

        var wrapped = EmitWrapper(
            GenerateProgramSource(normalisedGoal, debug, debugWait, dapPort),
            new[] { ("bundle.shum", bundleBytes) }, Array.Empty<string>(),
            outputPath, mode, verboseOut, diagnostics);
        if (!wrapped.Success) return wrapped;
        try
        {
            string? outputDir = Path.GetDirectoryName(wrapped.OutputPath);
            // copy each --foreign-dll next to the
            // produced executable. The runtime's LoadBundle path
            // (called from the generated Program.Main) probes the
            // executable's AppContext.BaseDirectory for the names
            // recorded in Bundle.ForeignAssemblies, so a sibling
            // layout is exactly what it expects.
            if (foreignDllPaths is not null && foreignDllPaths.Count > 0)
            {
                string sideDir = string.IsNullOrEmpty(outputDir)
                    ? Directory.GetCurrentDirectory() : outputDir;
                foreach (var src in foreignDllPaths)
                {
                    string dst = Path.Combine(sideDir, Path.GetFileName(src));
                    if (Path.GetFullPath(src) != Path.GetFullPath(dst))
                    {
                        File.Copy(src, dst, overwrite: true);
                        verboseOut?.WriteLine($"shumway-exe: copied foreign dll '{Path.GetFileName(src)}'");
                    }
                }
            }
            // ADR-024: copy each --native-dll next to the executable too, so the
            // LoadBundle native-library auto-load (Bundle.NativeLibraries) finds them
            // in the executable's directory.
            if (nativeDllPaths is not null && nativeDllPaths.Count > 0)
            {
                string sideDir = string.IsNullOrEmpty(outputDir)
                    ? Directory.GetCurrentDirectory() : outputDir;
                foreach (var src in nativeDllPaths)
                {
                    string dst = Path.Combine(sideDir, Path.GetFileName(src));
                    if (Path.GetFullPath(src) != Path.GetFullPath(dst))
                    {
                        File.Copy(src, dst, overwrite: true);
                        verboseOut?.WriteLine($"shumway-exe: copied native dll '{Path.GetFileName(src)}'");
                    }
                }
            }
            return wrapped;
        }
        catch (Exception ex)
        {
            diagnostics.Add(new LinkDiagnostic(LinkSeverity.Error,
                "exe_emit_error", ex.Message));
            return new ExecutableEmitResult(false, null, diagnostics);
        }
    }

    /// <summary>Builds the single-file executable of a generated wrapper:
    /// <paramref name="programSource"/> as its Program.cs, each of
    /// <paramref name="resources"/> embedded under its name, referencing the
    /// engine assemblies beside this one plus <paramref name="extraReferences"/>
    /// (full paths). <c>shumway-link --exe</c> and the top level's
    /// <c>--save-toplevel</c> both build through it.</summary>
    internal static ExecutableEmitResult EmitWrapper(
        string programSource,
        IReadOnlyList<(string Name, byte[] Bytes)> resources,
        IReadOnlyList<string> extraReferences,
        string outputPath,
        ExecutableDeploymentMode mode = ExecutableDeploymentMode.FrameworkDependent,
        TextWriter? verboseOut = null,
        List<LinkDiagnostic>? diagnostics = null)
    {
        diagnostics ??= new List<LinkDiagnostic>();
        string finalPath = AdjustExecutableSuffix(outputPath);
        string tempDir = Path.Combine(Path.GetTempPath(),
            $"shumway-exe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string assemblyName = SanitiseAssemblyName(
                Path.GetFileNameWithoutExtension(finalPath));
            // The wrapper may not share a name with an assembly it references
            // (a top level saved as shumway.exe references shumway.dll); the
            // produced file is copied to finalPath under its own name anyway.
            foreach (string reference in extraReferences)
                if (string.Equals(Path.GetFileNameWithoutExtension(reference), assemblyName,
                        StringComparison.OrdinalIgnoreCase))
                    assemblyName += "_app";
#if NETFRAMEWORK
            // No RID on the Framework path (and net48 has no
            // RuntimeInformation.RuntimeIdentifier anyway): the stub is an
            // AnyCPU folder app.
            string rid = "";
            if (mode == ExecutableDeploymentMode.SelfContained)
                diagnostics.Add(new LinkDiagnostic(LinkSeverity.Warning,
                    "self_contained_ignored",
                    "--self-contained does not apply to a .NET Framework "
                    + "executable (the runtime ships with Windows); emitting "
                    + "the normal framework-dependent folder app."));
#else
            string rid = RuntimeInformation.RuntimeIdentifier;
#endif

            // Write wrapper sources.
            File.WriteAllText(Path.Combine(tempDir, "Program.cs"), programSource);
            var resourceNames = new List<string>(resources.Count);
            foreach (var (name, bytes) in resources)
            {
                File.WriteAllBytes(Path.Combine(tempDir, name), bytes);
                resourceNames.Add(name);
            }
            File.WriteAllText(Path.Combine(tempDir, $"{assemblyName}.csproj"),
                GenerateProjectFile(assemblyName, rid, mode, resourceNames, extraReferences));
            // Drop a repo-local nuget.config that clears any inherited
            // sources (corporate proxies, HTTP sources NuGet 6+
            // rejects, etc.) and only uses nuget.org. Otherwise a
            // global ~/.nuget config can break the build.
            File.WriteAllText(Path.Combine(tempDir, "nuget.config"),
                @"<?xml version=""1.0"" encoding=""utf-8""?>
<configuration>
  <packageSources>
    <clear />
    <add key=""nuget.org"" value=""https://api.nuget.org/v3/index.json"" />
  </packageSources>
</configuration>
");

#if NETFRAMEWORK
            // App.config for the Framework exe: lift the 2 GB per-array cap
            // (the engine's contiguous stacks hit it under heap-hungry
            // queries on x64); the SDK merges the build's auto-generated
            // binding redirects into the same file.
            File.WriteAllText(Path.Combine(tempDir, "App.config"),
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<configuration>\n"
                + "  <runtime>\n    <gcAllowVeryLargeObjects enabled=\"true\" />\n"
                + "  </runtime>\n</configuration>\n");

            verboseOut?.WriteLine($"shumway-exe: temp project at {tempDir}, "
                + "target=net48 folder app.");

            string publishDir = Path.Combine(tempDir, "out");
            var (exitCode, stdout, stderr) = RunDotnetBuildFx(tempDir, assemblyName,
                publishDir, verboseOut);
            if (exitCode != 0)
            {
                diagnostics.Add(new LinkDiagnostic(LinkSeverity.Error,
                    "build_failed",
                    $"`dotnet build` exited with code {exitCode}.\n"
                    + $"stdout:\n{stdout}\n"
                    + $"stderr:\n{stderr}"));
                return new ExecutableEmitResult(false, null, diagnostics);
            }

            string producedPath = Path.Combine(publishDir, assemblyName + ".exe");
            if (!File.Exists(producedPath))
            {
                diagnostics.Add(new LinkDiagnostic(LinkSeverity.Error,
                    "exe_not_found",
                    $"Expected exe at '{producedPath}' but it does not exist."));
                return new ExecutableEmitResult(false, null, diagnostics);
            }

            string? outputDir = Path.GetDirectoryName(finalPath);
            if (!string.IsNullOrEmpty(outputDir))
                Directory.CreateDirectory(outputDir);
            File.Copy(producedPath, finalPath, overwrite: true);
            string sideTargetDir = string.IsNullOrEmpty(outputDir)
                ? Directory.GetCurrentDirectory() : outputDir!;
            // Framework deployment is a folder: the engine DLLs and the
            // app config travel next to the exe (no single-file publish on
            // net48). The config is renamed to match the final exe name.
            foreach (string dll in Directory.GetFiles(publishDir, "*.dll"))
            {
                string dst = Path.Combine(sideTargetDir, Path.GetFileName(dll));
                if (Path.GetFullPath(dll) != Path.GetFullPath(dst))
                    File.Copy(dll, dst, overwrite: true);
            }
            string producedConfig = producedPath + ".config";
            if (File.Exists(producedConfig))
                File.Copy(producedConfig,
                    Path.Combine(sideTargetDir, Path.GetFileName(finalPath) + ".config"),
                    overwrite: true);
            verboseOut?.WriteLine($"shumway-exe: wrote {finalPath} "
                + $"({new FileInfo(finalPath).Length:N0} bytes) + engine DLLs "
                + "+ config alongside (net48 folder deployment).");
#else
            verboseOut?.WriteLine($"shumway-exe: temp project at {tempDir}, rid={rid}, "
                + $"mode={(mode == ExecutableDeploymentMode.SelfContained ? "self-contained" : "framework-dependent")}.");

            // Run dotnet publish.
            string publishDir = Path.Combine(tempDir, "publish");
            var (exitCode, stdout, stderr) = RunDotnetPublish(tempDir, assemblyName,
                rid, mode, publishDir, verboseOut);
            if (exitCode != 0)
            {
                diagnostics.Add(new LinkDiagnostic(LinkSeverity.Error,
                    "publish_failed",
                    $"`dotnet publish` exited with code {exitCode}.\n"
                    + $"stdout:\n{stdout}\n"
                    + $"stderr:\n{stderr}"));
                return new ExecutableEmitResult(false, null, diagnostics);
            }

            string producedName = assemblyName + (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? ".exe" : "");
            string producedPath = Path.Combine(publishDir, producedName);
            if (!File.Exists(producedPath))
            {
                diagnostics.Add(new LinkDiagnostic(LinkSeverity.Error,
                    "exe_not_found",
                    $"Expected single-file exe at '{producedPath}' but it does not exist."));
                return new ExecutableEmitResult(false, null, diagnostics);
            }

            string? outputDir = Path.GetDirectoryName(finalPath);
            if (!string.IsNullOrEmpty(outputDir))
                Directory.CreateDirectory(outputDir);
            File.Copy(producedPath, finalPath, overwrite: true);
            verboseOut?.WriteLine($"shumway-exe: wrote {finalPath} "
                + $"({new FileInfo(finalPath).Length:N0} bytes).");
#endif

            return new ExecutableEmitResult(true, finalPath, diagnostics);
        }
        catch (Exception ex)
        {
            diagnostics.Add(new LinkDiagnostic(LinkSeverity.Error,
                "exe_emit_error", ex.Message));
            return new ExecutableEmitResult(false, null, diagnostics);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ----- Wrapper source generation -----

    private static string GenerateProgramSource(
        string goalWithTrailingDot, bool debug, bool debugWait, int? dapPort)
    {
        // Escape for a C# string literal (verbatim form so backslashes
        // pass through cleanly).
        string escaped = goalWithTrailingDot.Replace("\"", "\"\"");

        // ADR-035 — a --debug exe compiles its modules debuggable and materialises their
        // embedded source, so a debugger attached to the process (at any time) can set
        // breakpoints and step. --debug-wait additionally blocks at startup until a debugger
        // has attached and armed its breakpoints, so the very first goal can be stopped in.
        string debugBanner = debugWait
            ? @"System.Console.Error.WriteLine(
                ""shumway: debug mode active; waiting for a debugger to attach..."");"
            : @"if (System.Environment.GetEnvironmentVariable(""SHUMWAY_DEBUG_DIAG"") == ""1"")
                System.Console.Error.WriteLine(""shumway: debug mode active."");";
        // ADR-036 — a baked DAP port: the executable listens for VS Code on
        // 127.0.0.1:<port> whenever it runs. The SHUMWAY_DAP_PORT environment variable
        // has precedence over the bake (DebugOptions' own default reads it: any set
        // value decides, 0/unparseable = off), so the bake fills in only when the
        // environment says nothing.
        string dapBake = dapPort is int p
            ? $@"
            if (System.Environment.GetEnvironmentVariable(""SHUMWAY_DAP_PORT"") is null)
                debugOptions.DapPort = {p};"
            : "";
        string engineConstruction = debug
            ? $@"{debugBanner}
            var debugOptions = new Shumway.Embedding.Debugging.DebugOptions
            {{ WaitForAttach = {(debugWait ? "true" : "false")} }};{dapBake}
            // The argv flag is the arguments without the program path, as
            // the top level gives what follows --; a -- here is an argument.
            // Set before the bundle's initialization goals run.
            var engine = PrologEngine.FromBundle(LoadEmbeddedBundle(), debugOptions, args);"
            : @"// The argv flag is the arguments without the program path, as
            // the top level gives what follows --; a -- here is an argument.
            // Set before the bundle's initialization goals run.
            var engine = PrologEngine.FromBundle(LoadEmbeddedBundle(), null, args);";

        return $@"using Shumway.Embedding;
using System.IO;
using System.Reflection;

internal static class Program
{{
    public static int Main(string[] args)
    {{
        PrologEngine started = null;
        try
        {{
            // Fast startup: a bare engine loads the bundle's baked, precompiled
            // prelude (shumway-link --exe bakes it) instead of parsing +
            // compiling the ~780-line prelude at runtime; falls back to
            // consulting it if the bundle carries none.
            {engineConstruction}
            started = engine;
            // SHUMWAY_IL_PROMOTE=N[,callsPerByte] sets the Tier-1 promotion
            // threshold (0 runs Tier-0 only); SHUMWAY_IL_DEBUG=1 injects
            // post-opcode WAM-semantics assertions in the IL.
            if (Shumway.Embedding.IlPromotionStore.ReadPromotionThreshold(
                    System.Environment.GetEnvironmentVariable(""SHUMWAY_IL_PROMOTE"")) is int promoteN)
                engine.IlPromotion.Threshold = promoteN;
            if (System.Environment.GetEnvironmentVariable(""SHUMWAY_IL_DEBUG"") == ""1"")
                Shumway.Compiler.Il.IlPredicateCompiler.DebugMode = true;
            if (System.Environment.GetEnvironmentVariable(""SHUMWAY_CP_TRACE"") == ""1"")
                Shumway.Core.Activation.TraceCpStack = true;
            var sol = engine.Query(@""{escaped}"");
            // halt/1 inside the goal is captured by the engine into
            // LastHaltExitCode; honour it as the process exit code,
            // matching SWI / SICStus stand-alone semantics. Without
            // this a Blint-like program that ends with halt(0) would
            // come back as a failed solution and the wrapper would
            // exit 1 even though the program succeeded.
            if (engine.LastHaltExitCode is int haltCode)
                return haltCode;
            return sol.Success ? 0 : 1;
        }}
        catch (Shumway.Core.PrologHaltException halted)
        {{
            // halt/0-1 in an initialization goal, which runs as the bundle loads.
            return halted.ExitCode;
        }}
        catch (Shumway.Core.PrologAbortException)
        {{
            // abort/0 with no top level to return to: exit 1, as GNU and SWI do.
            System.Console.Error.WriteLine(""% Execution aborted."");
            return 1;
        }}
        catch (Shumway.Embedding.ShumwayPrologException ex)
            when (ex.InnerException is Shumway.Core.PrologRuntimeException raised)
        {{
            System.Console.Error.WriteLine(""shumway: uncaught: "" + raised.Message);
            return 2;
        }}
        catch (System.Exception ex)
        {{
            System.Console.Error.WriteLine(""shumway: error: "" + ex.Message);
            return 2;
        }}
        finally
        {{
            // What the program wrote to streams it did not close.
            if (started != null) started.CloseStreams();
        }}
    }}

    private static Bundle LoadEmbeddedBundle()
    {{
        var asm = Assembly.GetExecutingAssembly();
        string? name = null;
        foreach (var n in asm.GetManifestResourceNames())
            if (n.EndsWith(""bundle.shum"")) {{ name = n; break; }}
        if (name is null)
            throw new System.InvalidOperationException(
                ""shumway-exe: bundle.shum resource not found in the binary."");
        using var stream = asm.GetManifestResourceStream(name)!;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return BundleReader.FromBytes(ms.ToArray());
    }}
}}
";
    }

    internal static string GenerateProjectFile(string assemblyName, string rid,
        ExecutableDeploymentMode mode, IReadOnlyList<string> resourceNames,
        IReadOnlyList<string> extraReferences)
    {
        // Locate the engine assemblies next to the running shumway-link
        // process. They are shipped alongside it; the temp project
        // references them via absolute HintPath. On net48 that directory
        // holds the net48 flavors, so the stub inherits the toolchain's TFM
        // by construction.
        string linkerDir = EngineDirectory();
        var references = new StringBuilder();
        var dlls = new List<string>(EnumerateRequiredAssemblies(linkerDir, extraReferences));
        dlls.AddRange(extraReferences);
        foreach (string dll in dlls)
        {
            string asmName = Path.GetFileNameWithoutExtension(dll);
            references.AppendLine($"    <Reference Include=\"{asmName}\">");
            references.AppendLine($"      <HintPath>{dll}</HintPath>");
            references.AppendLine($"      <Private>true</Private>");
            references.AppendLine($"    </Reference>");
        }
        var resourceItems = new StringBuilder();
        foreach (string name in resourceNames)
            resourceItems.AppendLine($"    <EmbeddedResource Include=\"{name}\" />");
#if NETFRAMEWORK
        // Framework stub: no RID / single-file / self-contained — the output
        // is a folder app (exe + DLLs + config). LangVersion latest because
        // the generated wrapper uses modern syntax and net48 defaults to 7.3.
        _ = rid; _ = mode;
        return $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net48</TargetFramework>
    <LangVersion>latest</LangVersion>
    <AssemblyName>{assemblyName}</AssemblyName>
    <AutoGenerateBindingRedirects>true</AutoGenerateBindingRedirects>
    <ImplicitUsings>disable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
{references}
  </ItemGroup>
  <ItemGroup>
{resourceItems}  </ItemGroup>
</Project>
";
#else
        string selfContained = mode == ExecutableDeploymentMode.SelfContained
            ? "true" : "false";
        // EnableCompressionInSingleFile requires SelfContained=true
        // (NETSDK1176). Toggle the property accordingly.
        string compressionProp = mode == ExecutableDeploymentMode.SelfContained
            ? "    <EnableCompressionInSingleFile>true</EnableCompressionInSingleFile>\n"
            : "";
        return $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <RollForward>Major</RollForward>
    <AssemblyName>{assemblyName}</AssemblyName>
    <RuntimeIdentifier>{rid}</RuntimeIdentifier>
    <SelfContained>{selfContained}</SelfContained>
    <PublishSingleFile>true</PublishSingleFile>
    <IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>
{compressionProp}    <TieredPGO>false</TieredPGO>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
{references}
  </ItemGroup>
  <ItemGroup>
{resourceItems}  </ItemGroup>
</Project>
";
#endif
    }

    /// <summary>Where the engine's assemblies are: the directory this one was
    /// loaded from, or the application's own in a single-file app, where an
    /// assembly has no file of its own.</summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "An empty location (a single-file app) falls back to the application's directory.")]
    internal static string EngineDirectory()
    {
        string location = typeof(ExecutableEmitter).Assembly.Location;
        return location.Length > 0 ? Path.GetDirectoryName(location) ?? "" : AppContext.BaseDirectory;
    }

    /// <summary>The assemblies in <paramref name="dir"/>, the linker's own
    /// directory, that a program built on the engine needs: what
    /// Shumway.Embedding references, directly or not, Shumway.Libraries (the
    /// engine loads it by name), and what each of <paramref name="roots"/>
    /// references. The roots themselves are the caller's to reference.</summary>
    internal static IEnumerable<string> EnumerateRequiredAssemblies(string dir,
        IReadOnlyList<string>? roots = null)
    {
#if NETFRAMEWORK
        // The net48 toolchain holds the engine and the compatibility packages
        // (System.Memory etc.) the Framework stub cannot restore, and no tool's
        // own assembly: the wasm baker is net10 only.
        foreach (string file in Directory.GetFiles(dir, "Shumway.*.dll"))
            yield return file;
        foreach (string file in Directory.GetFiles(dir, "System.*.dll"))
            yield return file;
        string bcl = Path.Combine(dir, "Microsoft.Bcl.AsyncInterfaces.dll");
        if (File.Exists(bcl)) yield return bcl;
#else
        // Not every Shumway.*.dll beside the linker: a reference is published
        // whether the program uses it or not, so a tool's own assembly (the wasm
        // baker, and the package it pulls in) would ride along in every
        // executable.
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<(string Path, bool Include)>();
        void Reach(string path, bool include)
        {
            if (File.Exists(path) && named.Add(Path.GetFileNameWithoutExtension(path)))
                pending.Push((path, include));
        }
        Reach(Path.Combine(dir, typeof(PrologEngine).Assembly.GetName().Name + ".dll"), true);
        Reach(Path.Combine(dir, LibraryBundles.AssemblyName + ".dll"), true);
        if (roots is not null)
            foreach (string root in roots) Reach(root, false);
        while (pending.Count > 0)
        {
            var (path, include) = pending.Pop();
            if (include) yield return path;
            using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(path));
            if (!pe.HasMetadata) continue;
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            foreach (var handle in metadata.AssemblyReferences)
                Reach(Path.Combine(dir,
                    metadata.GetString(metadata.GetAssemblyReference(handle).Name) + ".dll"), true);
        }
#endif
    }

    /// <summary>Appends process arguments portably: ArgumentList on modern
    /// .NET; an escaped Arguments string on net48 (which lacks ArgumentList).</summary>
    internal static void AddProcessArgs(ProcessStartInfo psi, params string[] args)
    {
#if NETFRAMEWORK
        var sb = new StringBuilder(psi.Arguments);
        foreach (string a in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
            {
                sb.Append(a);
                continue;
            }
            // Standard Windows quoting: backslashes double before a quote.
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in a)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') sb.Append('\\', backslashes * 2 + 1);
                else sb.Append('\\', backslashes);
                backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2).Append('"');
        }
        psi.Arguments = sb.ToString();
#else
        foreach (string a in args) psi.ArgumentList.Add(a);
#endif
    }

    internal static string DescribeProcessArgs(ProcessStartInfo psi)
#if NETFRAMEWORK
        => psi.Arguments;
#else
        => string.Join(" ", psi.ArgumentList);
#endif

    // ----- Tool invocation -----

#if NETFRAMEWORK
    private static (int ExitCode, string Stdout, string Stderr) RunDotnetBuildFx(
        string projectDir, string assemblyName, string outputDir, TextWriter? verboseOut)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = projectDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        AddProcessArgs(psi,
            "build", $"{assemblyName}.csproj",
            "-c", "Release",
            "-o", outputDir,
            "--nologo", "-v", "quiet");
        verboseOut?.WriteLine("shumway-exe: dotnet " + DescribeProcessArgs(psi));
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }
#else
    private static (int ExitCode, string Stdout, string Stderr) RunDotnetPublish(
        string projectDir, string assemblyName, string rid,
        ExecutableDeploymentMode mode, string outputDir, TextWriter? verboseOut)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = projectDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("publish");
        psi.ArgumentList.Add($"{assemblyName}.csproj");
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("-r"); psi.ArgumentList.Add(rid);
        psi.ArgumentList.Add($"-p:SelfContained={(mode == ExecutableDeploymentMode.SelfContained ? "true" : "false")}");
        psi.ArgumentList.Add("-p:PublishSingleFile=true");
        psi.ArgumentList.Add("-o"); psi.ArgumentList.Add(outputDir);
        psi.ArgumentList.Add("--nologo");
        psi.ArgumentList.Add("-v"); psi.ArgumentList.Add("quiet");

        verboseOut?.WriteLine("shumway-exe: dotnet " + string.Join(" ", psi.ArgumentList));
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }
#endif

    private static string AdjustExecutableSuffix(string path)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return path;
        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? path : path + ".exe";
    }

    internal static string SanitiseAssemblyName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        string s = sb.ToString();
        if (s.Length == 0 || char.IsDigit(s[0])) s = "_" + s;
        return s;
    }
}
