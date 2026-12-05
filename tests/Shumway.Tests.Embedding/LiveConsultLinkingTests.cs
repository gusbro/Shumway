using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// Phase 33 (Logtalk bring-up): a <c>consult/1</c> issued from inside a live
/// query must make the consulted (static) predicates reachable in the same
/// query — Logtalk's <c>'$lgt_load_prolog_code'</c> loads each entity's
/// compiled scratch file mid-<c>'$lgt_runtime_initialization'</c> and then
/// meta-calls the freshly loaded predicates. The predicates are compiled with
/// the same static pipeline as a top-level consult (one code path) and
/// live-linked into the running query's code space.
/// </summary>
public class LiveConsultLinkingTests
{
    private static string WriteTemp(string text)
    {
        string path = System.IO.Path.GetTempFileName();
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    // A static predicate with a body disjunction is the canonical case that
    // broke under the old two-schemes divergence ($shum_disj_N helper existence
    // error): MetaTransform lifts the (X=a;X=b) into a $shum_disj auxiliary that
    // the live-link must compile and resolve just like setup does.
    [Fact]
    public void MidQueryConsult_StaticPredicateWithDisjunction_MetaCallReachesIt()
    {
        string path = WriteTemp("p(a).\np(X) :- (X = b ; X = c).\n");
        try
        {
            var engine = new PrologEngine();
            string p = path.Replace("\\", "/");
            // consult mid-query, then meta-call p/1 (call/1 resolves the goal
            // through CurrentFunctorAddresses — the runtime dispatch path
            // Logtalk uses).
            var sols = engine.QueryAll($"consult('{p}'), findall(X, call(p(X)), Xs).");
            var list = new System.Collections.Generic.List<Solution>();
            foreach (var s in sols) { list.Add(s); break; }
            Assert.Single(list);
            var xs = list[0]["Xs"];
            // Xs = [a, b, c]
            Assert.Equal("[a,b,c]", RenderList(xs));
        }
        finally { System.IO.File.Delete(path); }
    }

    // Direct (non-meta) call to the mid-query-consulted predicate, sequenced
    // after the consult in the same query. The call goal is part of the query
    // body, compiled at setup — but it is itself a runtime dispatch through
    // the goal's functor, so the live-linked address resolves.
    [Fact]
    public void MidQueryConsult_ThenDirectCall_Succeeds()
    {
        string path = WriteTemp("greeting(hello).\ngreeting(world).\n");
        try
        {
            var engine = new PrologEngine();
            string p = path.Replace("\\", "/");
            var sol = engine.Query($"consult('{p}'), call(greeting(G)).");
            Assert.True(sol.Success);
            Assert.Equal(new AtomTerm("hello"), sol["G"]);
        }
        finally { System.IO.File.Delete(path); }
    }

    // Two files consulted in sequence in one query, where the second calls a
    // predicate the first defines: cross-batch resolution via bare aliases.
    [Fact]
    public void MidQueryConsult_TwoFiles_SecondCallsFirst()
    {
        string a = WriteTemp("base(1).\nbase(2).\n");
        string b = WriteTemp("derived(X) :- base(X).\n");
        try
        {
            var engine = new PrologEngine();
            string pa = a.Replace("\\", "/");
            string pb = b.Replace("\\", "/");
            var sol = engine.Query(
                $"consult('{pa}'), consult('{pb}'), findall(X, call(derived(X)), Xs).");
            Assert.True(sol.Success);
            Assert.Equal("[1,2]", RenderList(sol["Xs"]));
        }
        finally { System.IO.File.Delete(a); System.IO.File.Delete(b); }
    }

    // A reload redirects the old entry with a 5-byte execute. A predicate of one
    // instruction (a fact with only anonymous arguments is a lone proceed, a
    // clause that fails a lone fail) has to leave room for it: otherwise the
    // redirect writes over the predicate laid after it, and that one's own
    // redirect over the first's operand. A mutation testing tool reloads its
    // mutants this way, inside one query.
    [Fact]
    public void MidQueryReload_OfAOneInstructionPredicate_LeavesTheNextOneIntact()
    {
        string v1 = WriteTemp("tiny(_).\nnext(X) :- X is 4 + 2 - 1.\n");
        string v2 = WriteTemp("tiny(_) :- fail.\nnext(X) :- X is 4 + 2 - 2.\n");
        try
        {
            var engine = new PrologEngine();
            string p1 = v1.Replace("\\", "/");
            string p2 = v2.Replace("\\", "/");

            var sol = engine.Query($@"consult('{p1}'), tiny(a), next(A), A == 5,
                reconsult('{p2}'), \+ tiny(a), next(B), B == 4,
                reconsult('{p1}'), tiny(a), next(C), C == 5.");

            Assert.True(sol.Success);
        }
        finally { System.IO.File.Delete(v1); System.IO.File.Delete(v2); }
    }

    // A library a running goal loads links its publics into that goal's code.
    // A public whose name the program also defines in `user` (clpr's {}/1 and
    // Logtalk's {File} shortcut) is the bare definition, as the full setup has
    // it: the library's own qualified calls reach it, and user's calls still
    // reach user's. The bare name was an alias of user's, and the load skipped
    // the library's as if it were already linked.
    [Fact]
    public void ALibraryLoadedByARunningGoal_KeepsAPublicTheProgramAlsoDefines()
    {
        var e = new PrologEngine { Out = new System.IO.StringWriter() };
        e.ConsultString("{X} :- write(user_braces(X)), nl.");
        Assert.True(e.Query("use_module(library(clpr), []), clpr:{X > 1, X < 3}, \\+ X = 0.").Success);
        string file = WriteTemp(":- use_module(library(clpr), []).\np(X) :- clpr:{X > 1, X < 3}.\n").Replace('\\', '/');
        var f = new PrologEngine { Out = new System.IO.StringWriter() };
        f.ConsultString("{X} :- write(user_braces(X)), nl.");
        Assert.True(f.Query($"consult('{file}'), p(X), \\+ X = 0.").Success);
        Assert.DoesNotContain("user_braces", e.Out!.ToString() + f.Out!.ToString());
        // user's own stays user's, in the query that loaded and after it.
        Assert.True(f.Query("{same_query}, p(Y), \\+ Y = 0.").Success);
        Assert.True(f.Query("{next_query}.").Success);
        Assert.Contains("user_braces(same_query)", f.Out!.ToString());
        Assert.Contains("user_braces(next_query)", f.Out!.ToString());
    }

    // The same within the one query that loads the library: user's {}/1 is
    // not turned into a way to the library's.
    [Fact]
    public void ALibraryLoadedByARunningGoal_LeavesTheProgramsDefinitionItsOwn()
    {
        var e = new PrologEngine { Out = new System.IO.StringWriter() };
        e.ConsultString("{X} :- write(user_braces(X)), nl.");
        Assert.True(e.Query("use_module(library(clpr), []), {after_load}, clpr:{X > 1}, \\+ X = 0.").Success);
        Assert.Contains("user_braces(after_load)", e.Out!.ToString());
    }

    private static string RenderList(Term? t)
    {
        var sb = new System.Text.StringBuilder("[");
        bool first = true;
        while (t is CompoundTerm c && c.Functor == "." && c.Args.Length == 2)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(RenderTerm(c.Args[0]));
            t = c.Args[1];
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string RenderTerm(Term? t) => t switch
    {
        AtomTerm a => a.Name,
        IntTerm i => i.Value.ToString(),
        _ => t?.ToString() ?? "?",
    };
}
