namespace Shumway.Core;

/// <summary>The ISO <c>unknown</c> prolog flag's runtime action,
/// mirrored onto <see cref="Activation.OnUnknown"/> by the embedding layer (at
/// query setup from the engine flags, and live when
/// <c>set_prolog_flag(unknown, _)</c> runs mid-query).</summary>
public enum UnknownAction : byte
{
    /// <summary>ISO default: raise <c>existence_error(procedure, Name/Arity)</c>.</summary>
    Error = 0,

    /// <summary>Fail silently (classic DEC-10 / Arity behaviour).</summary>
    Fail = 1,

    /// <summary>Print a warning to standard error, then fail.</summary>
    Warning = 2,
}

/// <summary>The single decision point for a call to an undefined
/// procedure. Every dispatch path that used to throw
/// <see cref="PrologRuntimeException.UndefinedProcedure"/> unconditionally
/// now asks <see cref="Fails"/>: under <c>unknown=error</c> it throws exactly
/// as before; under <c>fail</c>/<c>warning</c> it returns true and the caller
/// fails through its normal backtrack path.</summary>
public static class UnknownProcedure
{
    /// <summary>Returns true when the caller should FAIL (flag is
    /// <c>fail</c>, or <c>warning</c> after printing one); throws the ISO
    /// <c>existence_error</c> when the flag is <c>error</c>.
    /// <paramref name="goalModule"/> is the atom of the module a goal held in a
    /// variable was looked up in, -1 with none: the error names it.</summary>
    public static bool Fails(Activation engine, int functorId, int goalModule = -1)
    {
        // A `:- discontiguous` / `:- multifile` declaration makes the
        // predicate known even before any clause exists, so the call fails
        // instead of raising — independently of the `unknown` flag.
        if (engine.DeclaredEmptyFids?.Contains(functorId) == true) return true;
        switch (engine.OnUnknown)
        {
            case UnknownAction.Fail:
                return true;
            case UnknownAction.Warning:
                var unknown = PrologRuntimeException.UndefinedProcedure(engine, InGoalModule(functorId, goalModule));
                System.Console.Error.WriteLine("warning: unknown procedure "
                    + (unknown.Module is null ? "" : unknown.Module + ":") + unknown.Detail);
                return true;
            default:
                if (System.Environment.GetEnvironmentVariable("SHUMWAY_UNDEF_DIAG") == "1")
                {
                    var (aid2, ar2) = FunctorTable.Lookup(functorId);
                    string inMap = "no-map";
                    if (engine.CurrentFunctorAddresses is { } m2)
                        inMap = m2.TryGetValue(functorId, out int a3)
                            ? $"map={a3} progByte=0x{(engine.CurrentProgram is { } p2 && a3 >= 0 && a3 < p2.Length ? p2[a3] : 0xEE):X2}"
                            : "not-in-map";
                    bool vis = engine.LiveConsultVisibleFids?.Contains(functorId) ?? false;
                    System.Console.Error.WriteLine(
                        $"[UNDEF] {AtomTable.GetById(aid2)?.Name}/{ar2} pc={engine.P}"
                        + $" cp={engine.Cp} cpIsMarker={Activation.IsResumeMarker(engine.Cp)}"
                        + $" caller={engine.ResolveAddressToLabel?.Invoke(engine.P) ?? "?"}"
                        + $" {inMap} visible={vis}");
                }
                throw PrologRuntimeException.UndefinedProcedure(engine, InGoalModule(functorId, goalModule));
        }
    }

    private static readonly int PreludeAtomId = AtomTable.Intern("$prelude", permanent: true).Id;

    // A goal the prelude calls for the program is no goal of the prelude's.
    private static int InGoalModule(int functorId, int goalModule)
    {
        if (goalModule < 0 || goalModule == PreludeAtomId || ModuleQualify.TryDemangle(functorId, out _, out _)) return functorId;
        var (atomId, arity) = FunctorTable.Lookup(functorId);
        return ModuleQualify.Mangle(goalModule, atomId, arity);
    }
}
