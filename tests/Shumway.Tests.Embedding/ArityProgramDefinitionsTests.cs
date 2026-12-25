using System.Collections.Generic;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-059, Arity amendment: under <c>arity_compat</c> what
/// a program defines is the program's. A predicate a module keeps to itself
/// runs in that module whatever the engine provides under the name; a public
/// one that the prelude defines is the program's for the whole program, while
/// the prelude goes on calling its own; the predicates of the C interface, a
/// public builtin and what the compiler lowers stay the engine's.</summary>
public sealed class ArityProgramDefinitionsTests
{
    private static ShmoCompileResult Compile(string module, string source)
    {
        var r = ShmoCompiler.TryCompileSource(source, module, arityCompat: true);
        Assert.True(r.Success, string.Join("; ", r.Errors));
        return r;
    }

    private static LinkResult Link(bool compiledIl, string entry, int arity, params ShmoCompileResult[] modules)
        => ShmoLinker.Link(new LinkConfig
        {
            Objects = modules.Select(m => m.Object!).ToArray(),
            EntryPoints = new[] { new PredicateRef(entry, arity) },
            IncludeCompiledIl = compiledIl,
        });

    // A link is the slow part of these tests, and a few links serve most of
    // them: each is made once.
    private static readonly Dictionary<string, LinkResult> s_links = new();

    private static LinkResult LinkOnce(string key, System.Func<LinkResult> link)
    {
        lock (s_links)
        {
            if (!s_links.TryGetValue(key, out var linked)) s_links[key] = linked = link();
            return linked;
        }
    }

    private static LinkResult DefsAndUses(bool compiledIl)
        => LinkOnce($"defs, uses, il={compiledIl}",
            () => Link(compiledIl, "ask", 2, Compile("defs", Defs), Compile("uses", Uses)));

    // An engine that loads the bundle, or one that starts from it, as an
    // executable does: that one runs on the prelude the bundle carries.
    // Each reads the bundle from the bytes, so a link shared between tests
    // shares no bundle between engines.
    private static PrologEngine Load(LinkResult linked, bool startFromIt = false)
    {
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var bundle = BundleReader.FromBytes(linked.Bytes!);
        if (startFromIt) return PrologEngine.FromBundle(bundle);
        var engine = new PrologEngine();
        engine.LoadBundle(bundle);
        return engine;
    }

    private static string Ask(PrologEngine engine, string goal)
    {
        var answer = engine.Query(goal);
        Assert.True(answer.Success, goal);
        return answer.Bindings["R"].ToString()!;
    }

    // ---- a predicate the module keeps to itself ----

    // succ/2 is an engine builtin, atom_length/2 an ISO one, append/3 a
    // library builtin, select/3 a predicate of the prelude.
    private const string Own = @"
        :- public own/2.
        own(static_succ, R) :- succ(1, R).
        own(static_atom_length, R) :- atom_length(abc, R).
        own(static_append, R) :- append([1], [2], R).
        own(static_select, R) :- select(a, [a], R).
        own(meta_succ, R) :- G = succ(1, R), call(G).
        own(meta_append, R) :- G = append([1], [2], R), call(G).
        own(meta_select, R) :- G = select(a, [a], R), call(G).
        succ(_, mine).
        atom_length(_, mine).
        append(_, _, mine).
        select(_, _, mine).
        ";

    private const string Other = @"
        :- public other/2.
        other(succ, R) :- succ(1, R).
        other(atom_length, R) :- atom_length(abc, R).
        other(append, R) :- append([1], [2], R).
        other(select, R) :- select(a, [a], R).
        ";

    [Theory]
    [InlineData("static_succ")]
    [InlineData("static_atom_length")]
    [InlineData("static_append")]
    [InlineData("static_select")]
    [InlineData("meta_succ")]
    [InlineData("meta_append")]
    [InlineData("meta_select")]
    public void APredicateAModuleKeepsToItself_RunsInThatModule(string call)
    {
        var engine = Load(LinkOnce("own, other",
            () => Link(false, "own", 2, Compile("own", Own), Compile("other", Other))));
        Assert.Equal("mine", Ask(engine, $"own({call}, R)."));
    }

    [Theory]
    [InlineData("succ", "2")]
    [InlineData("atom_length", "3")]
    [InlineData("append", "[1,2]")]
    [InlineData("select", "[]")]
    public void APredicateAModuleKeepsToItself_IsNotAnotherModules(string call, string enginesAnswer)
    {
        var linked = LinkOnce("own, other, both entry points", () => ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { Compile("own", Own).Object!, Compile("other", Other).Object! },
            EntryPoints = new[] { new PredicateRef("own", 2), new PredicateRef("other", 2) },
        }));
        var engine = Load(linked);
        Assert.True(engine.Query($"other({call}, R), R == {enginesAnswer}.").Success,
            $"other({call}, R) did not give the engine's {enginesAnswer}");
    }

    // ---- what stays the engine's ----

    [Fact]
    public void APredicateOfTheCInterface_StaysTheEngines()
    {
        var compiled = Compile("iface", @"
            :- public probe/0.
            probe.
            make_prolog_string(_, mine).
            quote_str(_, mine).
            ");
        var defined = compiled.Object!.Defined.Select(d => d.Indicator).ToList();
        Assert.DoesNotContain(new PredicateRef("make_prolog_string", 2), defined);
        Assert.DoesNotContain(new PredicateRef("quote_str", 2), defined);
        Assert.Contains(new PredicateRef("probe", 0), defined);
    }

    [Fact]
    public void APublicBuiltin_StaysTheEngines_AndTheCompilerSaysSo()
    {
        var defs = Compile("defs", @"
            :- public append/3.
            :- visible append/3.
            append(_, _, mine).
            :- public answer/1.
            answer(R) :- append([1], [2], R).
            ");
        Assert.Contains(defs.Warnings, w => w.Message.Contains("append/3"));
        Assert.DoesNotContain(new PredicateRef("append", 3), defs.Object!.Defined.Select(d => d.Indicator));
        var engine = Load(Link(false, "answer", 1, defs));
        Assert.True(engine.Query("answer(R), R == [1, 2].").Success, "the module's call");
        Assert.True(engine.Query("G = append([1], [2], R), call(G), R == [1, 2].").Success, "a meta-call");
    }

    // forall/2 is the prelude's, and a call of it is lowered where it is
    // written: clauses for the name would run for a meta-call alone.
    [Theory]
    [InlineData("")]
    [InlineData(":- public forall/2.\n:- visible forall/2.\n")]
    public void AGoalTheCompilerLowers_StaysTheEngines(string declarations)
    {
        var lowered = Compile("lowered", declarations + @"
            forall(_, _) :- fail.
            :- public answer/2.
            answer(static, R) :- ( forall(fail, true) -> R = engine ; R = mine ).
            answer(meta, R) :- G = forall(fail, true), ( call(G) -> R = engine ; R = mine ).
            ");
        Assert.Contains(lowered.Warnings, w => w.Message.Contains("forall/2"));
        Assert.DoesNotContain(new PredicateRef("forall", 2), lowered.Object!.Defined.Select(d => d.Indicator));
        var engine = Load(Link(false, "answer", 2, lowered));
        Assert.Equal("engine", Ask(engine, "answer(static, R)."));
        Assert.Equal("engine", Ask(engine, "answer(meta, R)."));
    }

    // ---- a public predicate the prelude defines ----

    // All of these are the prelude's, and the prelude calls three of them:
    // permutation/2 calls select/3, subtract/3 calls memberchk/2 and
    // pairs_keys/2 calls pairs_keys_values/3. The program's maplist/3 is
    // declared visible as well, which makes it dynamic.
    private const string Defs = @"
        :- public select/3.
        select(_, _, mine).
        :- public memberchk/2.
        memberchk(_, _) :- fail.
        :- public pairs_keys_values/3.
        pairs_keys_values(_, mine, mine).
        :- public maplist/3.
        :- visible maplist/3.
        maplist(Closure, _, Closure).
        :- public type_error/3.
        type_error(_, _, recorded).
        ";

    private const string Uses = @"
        :- public ask/2.
        :- extrn select/3:far, maplist/3:far, type_error/3:far.
        ask(static_select, R) :- select(a, [a], R).
        ask(meta_select, R) :- G = select(a, [a], R), call(G).
        ask(static_maplist, R) :- maplist(closure, [1], R).
        ask(meta_maplist, R) :- G = maplist(closure, [1], R), call(G).
        ask(type_error, R) :- type_error(a, b, R).
        ask(engine_error, R) :- catch(must_be(integer, x), error(type_error(T, _), _), R = raised(T)).
        ask(engine_maplist, R) :- ( maplist(atom, [a, b]) -> R = ok ; R = failed ).
        ask(properties, R) :- findall(P, (predicate_property(select(_, _, _), P), P \= file(_)), R).
        ask(engine_permutations, R) :- findall(P, permutation([1, 2, 3], P), Ps), length(Ps, R).
        ask(engine_subtract, R) :- subtract([1, 2, 3], [2], L), length(L, R).
        ask(engine_pairs_keys, R) :- pairs_keys([a-1, b-2], [R|_]).
        ask(program_memberchk, R) :- ( memberchk(a, [a]) -> R = engine ; R = mine ).
        ";

    [Theory]
    [InlineData(false, "static_select", "mine")]
    [InlineData(false, "meta_select", "mine")]
    [InlineData(false, "static_maplist", "closure")]
    [InlineData(false, "meta_maplist", "closure")]
    [InlineData(false, "type_error", "recorded")]
    [InlineData(false, "program_memberchk", "mine")]
    [InlineData(false, "engine_error", "raised(integer)")]
    [InlineData(false, "engine_maplist", "ok")]
    [InlineData(true, "static_select", "mine")]
    [InlineData(true, "meta_select", "mine")]
    [InlineData(true, "static_maplist", "closure")]
    [InlineData(true, "meta_maplist", "closure")]
    [InlineData(true, "type_error", "recorded")]
    [InlineData(true, "engine_maplist", "ok")]
    public void APublicPredicateThePreludeDefines_IsThePrograms(bool compiledIl, string call, string expected)
        => ThePrograms(compiledIl, startFromIt: false, call, expected);

    [Theory]
    [InlineData(false, "static_select", "mine")]
    [InlineData(false, "meta_maplist", "closure")]
    [InlineData(false, "type_error", "recorded")]
    [InlineData(true, "static_select", "mine")]
    [InlineData(true, "meta_select", "mine")]
    [InlineData(true, "static_maplist", "closure")]
    [InlineData(true, "meta_maplist", "closure")]
    [InlineData(true, "type_error", "recorded")]
    [InlineData(true, "engine_maplist", "ok")]
    public void APublicPredicateThePreludeDefines_IsThePrograms_InAnEngineStartedFromTheBundle(
        bool compiledIl, string call, string expected)
        => ThePrograms(compiledIl, startFromIt: true, call, expected);

    [Theory]
    [InlineData(false, false, "engine_permutations", "6")]
    [InlineData(false, true, "engine_permutations", "6")]
    [InlineData(true, false, "engine_permutations", "6")]
    [InlineData(true, true, "engine_permutations", "6")]
    [InlineData(false, false, "engine_subtract", "2")]
    [InlineData(false, true, "engine_subtract", "2")]
    [InlineData(true, false, "engine_subtract", "2")]
    [InlineData(true, true, "engine_subtract", "2")]
    [InlineData(false, false, "engine_pairs_keys", "a")]
    [InlineData(false, true, "engine_pairs_keys", "a")]
    [InlineData(true, false, "engine_pairs_keys", "a")]
    [InlineData(true, true, "engine_pairs_keys", "a")]
    public void ThePrelude_GoesOnCallingItsOwn(bool compiledIl, bool startFromIt, string call, string expected)
        => ThePrograms(compiledIl, startFromIt, call, expected);

    private static void ThePrograms(bool compiledIl, bool startFromIt, string call, string expected)
    {
        var engine = Load(DefsAndUses(compiledIl), startFromIt);
        Assert.Equal(expected, Ask(engine, $"ask({call}, R)."));
        // And once everything that can be is compiled.
        Assert.True(engine.Query("compile_all.").Success);
        Assert.Equal(expected, Ask(engine, $"ask({call}, R)."));
    }

    // No predicate of the prelude calls these two, so the code that came
    // with the prelude stays in use: all of it but theirs.
    private const string DefsThePreludeDoesNotCall = @"
        :- public maplist/3.
        :- visible maplist/3.
        maplist(Closure, _, Closure).
        :- public type_error/3.
        type_error(_, _, recorded).
        ";

    private const string UsesOfThose = @"
        :- public ask/2.
        :- extrn maplist/3:far, type_error/3:far.
        ask(static_maplist, R) :- maplist(closure, [1], R).
        ask(meta_maplist, R) :- G = maplist(closure, [1], R), call(G).
        ask(type_error, R) :- type_error(a, b, R).
        ask(engine_permutations, R) :- findall(P, permutation([1, 2, 3], P), Ps), length(Ps, R).
        ";

    [Theory]
    [InlineData(false, false, "static_maplist", "closure")]
    [InlineData(false, false, "meta_maplist", "closure")]
    [InlineData(false, false, "type_error", "recorded")]
    [InlineData(false, false, "engine_permutations", "6")]
    [InlineData(true, true, "static_maplist", "closure")]
    [InlineData(true, true, "meta_maplist", "closure")]
    [InlineData(true, true, "type_error", "recorded")]
    [InlineData(true, true, "engine_permutations", "6")]
    public void APredicateThePreludeDoesNotCall_IsTheProgramsToo(
        bool compiledIl, bool startFromIt, string call, string expected)
    {
        var engine = Load(LinkOnce($"not called, il={compiledIl}", () => Link(compiledIl, "ask", 2,
            Compile("defs", DefsThePreludeDoesNotCall), Compile("uses", UsesOfThose))), startFromIt);
        Assert.Equal(expected, Ask(engine, $"ask({call}, R)."));
        Assert.True(engine.Query("compile_all.").Success);
        Assert.Equal(expected, Ask(engine, $"ask({call}, R)."));
    }

    [Fact]
    public void AReplacedPredicate_ReportsAsThePrograms()
    {
        var engine = Load(DefsAndUses(compiledIl: false));
        string properties = Ask(engine, "ask(properties, R).");
        Assert.Contains("redefined", properties);
        Assert.DoesNotContain("built_in", properties);
    }

    [Fact]
    public void TheLinkerSaysWhatTheProgramReplaces()
    {
        var linked = DefsAndUses(compiledIl: false);
        Assert.True(linked.Success);
        var notes = linked.Diagnostics.Where(d => d.Code == "replaces_engine_predicate").ToList();
        Assert.Contains(notes, n => n.Message.Contains("select/3") && n.Message.Contains("'defs'"));
        Assert.Contains(notes, n => n.Message.Contains("maplist/3"));
        Assert.Contains(notes, n => n.Message.Contains("type_error/3"));
        Assert.Equal(5, notes.Count);
    }

    // ---- the same, consulted ----

    [Theory]
    [InlineData("own(static_succ, R)", "mine")]
    [InlineData("own(static_atom_length, R)", "mine")]
    [InlineData("own(meta_append, R)", "mine")]
    [InlineData("ask(static_select, R)", "mine")]
    [InlineData("ask(meta_select, R)", "mine")]
    [InlineData("ask(meta_maplist, R)", "closure")]
    [InlineData("ask(type_error, R)", "recorded")]
    [InlineData("ask(engine_error, R)", "raised(integer)")]
    [InlineData("ask(engine_permutations, R)", "6")]
    [InlineData("ask(engine_subtract, R)", "2")]
    [InlineData("ask(program_memberchk, R)", "mine")]
    public void SourcesConsultedUnderTheFlag_FollowTheSameRule(string goal, string expected)
    {
        var engine = new PrologEngine { Out = new System.IO.StringWriter() };
        Assert.True(engine.Query("set_prolog_flag(arity_compat, true).").Success);
        // One module, user: the definitions of Own would meet those of Defs.
        engine.ConsultString(goal.StartsWith("own") ? Own : Defs + Uses);
        Assert.Equal(expected, Ask(engine, goal + "."));
    }

    // ---- a declaration of what stays the engine's ----

    // A declaration is part of a definition: public, dynamic or multifile,
    // what stays the engine's is refused with the warning of its clauses,
    // consulted or compiled, and assert adds nothing to it. The C interface
    // goes without a warning, as its clauses do.
    private const string NothingAdded =
        "\\+ catch(assertz(H), _, fail), \\+ catch(clause(H, _), _, fail).";

    [Theory]
    [InlineData(":- dynamic atom_length/2.", "atom_length/2", "atom_length(a, b)")]       // a builtin
    [InlineData(":- visible findall/3.", "findall/3", "findall(a, b, c)")]               // lowered
    [InlineData(":- multifile call/1.", "call/1", "call(a)")]                            // lowered
    [InlineData(":- public once/1.", "once/1", "once(a)")]                               // lowered
    [InlineData(":- dynamic make_prolog_string/2.", null, "make_prolog_string(a, b)")]   // C interface
    public void ADeclarationOfWhatStaysTheEngines_IsRefused(string declaration, string? pi, string head)
    {
        var warnings = new System.IO.StringWriter();
        var consulted = new PrologEngine { Out = new System.IO.StringWriter(), Warnings = warnings };
        Assert.True(consulted.Query("set_prolog_flag(arity_compat, true).").Success);
        consulted.ConsultString(declaration + "\nprobe.");
        if (pi is null) Assert.DoesNotContain(head.Split('(')[0], warnings.ToString());
        else Assert.Contains($"redefinition of builtin {pi} ignored", warnings.ToString());
        Assert.True(consulted.Query("probe.").Success);
        Assert.True(consulted.Query($"H = {head}, {NothingAdded}").Success, "consulted");

        var compiled = Compile("decl", ":- public probe/0.\n" + declaration + "\nprobe.\n");
        if (pi is null) Assert.DoesNotContain(compiled.Warnings, w => w.Message.Contains(head.Split('(')[0]));
        else Assert.Contains(compiled.Warnings, w => w.Message.Contains($"redefinition of builtin {pi} ignored"));
        var engine = Load(Link(false, "probe", 0, compiled));
        Assert.True(engine.Query("probe.").Success);
        Assert.True(engine.Query($"H = {head}, {NothingAdded}").Success, "compiled");
    }

    // Consulted the same: the refused declaration still says the name is the
    // program's, not the module's own, so its clauses go too.
    [Fact]
    public void APublicBuiltin_Consulted_StaysTheEngines()
    {
        var warnings = new System.IO.StringWriter();
        var engine = new PrologEngine { Out = new System.IO.StringWriter(), Warnings = warnings };
        Assert.True(engine.Query("set_prolog_flag(arity_compat, true).").Success);
        engine.ConsultString(":- public append/3.\nappend(_, _, mine).\nanswer(R) :- append([1], [2], R).\n");
        Assert.Contains("redefinition of builtin append/3 ignored", warnings.ToString());
        Assert.True(engine.Query("answer(R), R == [1, 2].").Success, "the module's call");
    }
}
