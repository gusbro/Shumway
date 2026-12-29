using System.Diagnostics;
using System.Reflection;

namespace Shumway.Embedding;

/// <summary>Whose code an exception comes from: the engine's or the host's.</summary>
internal static class ExceptionOrigin
{
    private static readonly HashSet<string> EngineAssemblies = new(StringComparer.Ordinal)
    {
        NameOf(typeof(Shumway.Core.Activation)),
        NameOf(typeof(Shumway.Compiler.Ast.Term)),
        NameOf(typeof(Shumway.Interpreter.BytecodeInterpreter)),
        NameOf(typeof(Shumway.Compiler.Il.IlPredicateCompiler)),
        NameOf(typeof(Shumway.Builtins.BuiltinsRegistry)),
        NameOf(typeof(ExceptionOrigin)),
        "Shumway.Compiler.Wasm",
    };

    private static string NameOf(Type type) => type.Assembly.GetName().Name!;

    /// <summary>Whether the host's C# threw <paramref name="ex"/>: the frame
    /// nearest the throw that is not the platform's is in no assembly of the
    /// engine. Asked of the stack and not of the builtin that was running: a
    /// predicate of the host may have run a query of its own, or be resumed on
    /// backtracking.</summary>
    public static bool IsHost(Exception ex)
    {
        while (ex is TargetInvocationException { InnerException: { } inner }) ex = inner;
        var trace = new StackTrace(ex, fNeedFileInfo: false);
        for (int i = 0; i < trace.FrameCount; i++)
        {
            if (trace.GetFrame(i) is not { } frame) continue;
#if NET9_0_OR_GREATER
            var method = DiagnosticMethodInfo.Create(frame);
            string? assembly = method?.DeclaringAssemblyName;
            string? type = method?.DeclaringTypeName;
#else
            var method = frame.GetMethod();
            string? assembly = method?.Module.Assembly.GetName().Name;
            string? type = method?.DeclaringType?.FullName;
#endif
            // A frame that names no type is code generated at run time.
            if (string.IsNullOrEmpty(assembly) || string.IsNullOrEmpty(type)) continue;
            int comma = assembly!.IndexOf(',');
            if (comma >= 0) assembly = assembly.Substring(0, comma);
            // The host's iterator, which may be one of the platform's own.
            if (type!.StartsWith(typeof(NonDetForeignCursor<>).FullName!, StringComparison.Ordinal)) return true;
            if (EngineAssemblies.Contains(assembly) || IsCompiledProlog(assembly, type)) return false;
            if (!IsPlatform(assembly)) return true;
        }
        return false;
    }

    private static bool IsCompiledProlog(string assembly, string type)
        => assembly.StartsWith("ShumwayCps", StringComparison.Ordinal)
            || type == Shumway.Compiler.Il.PersistedIlBuilder.TypeName;

    private static bool IsPlatform(string assembly)
        => assembly is "mscorlib" or "netstandard" or "System"
            || assembly.StartsWith("System.", StringComparison.Ordinal)
            || assembly.StartsWith("Microsoft.", StringComparison.Ordinal);
}
