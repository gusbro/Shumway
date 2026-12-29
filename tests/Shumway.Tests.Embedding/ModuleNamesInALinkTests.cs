using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-038: a name a <c>:- module/2</c> file calls and does not define
/// is the module's own, however the program was put together. A file compiled
/// alone cannot tell it from a global one; the link can.</summary>
public sealed partial class ModuleNamesInALinkTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"shum-names-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string Mod = """
        :- module(nlm, [add/1, get/1, made/1, pub/1, us/1, us2/1]).
        add(X) :- assertz(cnt(X)).
        get(L) :- findall(X, cnt(X), L).
        made(X) :- created_later(X).
        pub(X) :- shared(X).
        us(X) :- user:cnt(X).
        us2(X) :- user:helper(X).
        """;
    private const string Lib = """
        :- public shared/1.
        shared(s1).
        """;
    private const string Provider = """
        :- module(nlp, [foo/1]).
        foo(a).
        """;
    private const string Between = """
        :- module(nlb, [foo/1]).
        :- use_module(nlp, [foo/1]).
        """;
    private const string Main = """
        :- use_module(nlm).
        :- use_module(nlb).
        :- ensure_loaded(nll).
        :- dynamic cnt/1.
        :- public answers/1.
        cnt(main0).
        helper(h).
        t(G, X, R) :- catch((G -> R = X ; R = no), error(E, _), R = E).
        answers([A, B, C, D, E, F, G, H, I, J, K]) :-
            t(get(X0), X0, A),
            add(m), get(B), findall(X, cnt(X), C), t(nlm:cnt(X1), X1, D),
            t(made(X2), X2, E), assertz(nlm:created_later(now)), t(made(X3), X3, F),
            t(pub(X4), X4, G), t(us(X5), X5, H), t(us2(X6), X6, I),
            t(foo(X7), X7, J), M = nlb, t(M:foo(X8), X8, K).
        """;
    private const string Expected =
        "[existence_error(procedure, cnt/1), [m], [main0], m, "
        + "existence_error(procedure, created_later/1), now, s1, main0, h, a, a]";

    private string Write(string name, string text)
    {
        string path = Path.Combine(_dir, name + ".pl");
        File.WriteAllText(path, text);
        return path;
    }

    private string[] Files(string mod = Mod, string main = Main) => new[]
    {
        Write("nlmain", main), Write("nlm", mod), Write("nll", Lib), Write("nlp", Provider), Write("nlb", Between),
    };

    private static List<ShmoObject> Apart(string[] files)
        => files.Select(f => ShmoCompiler.CompileFile(f, ShmoBuildMode.Release)).ToList();

    private static List<ShmoObject> ByConsult(string file)
    {
        var errors = new List<ShmoCompileError>();
        var objects = ShmoViaConsult.Compile(file, Array.Empty<string>(), ShmoBuildMode.Release, errors);
        Assert.Empty(errors);
        return objects.Select(o => o.Object).ToList();
    }

    private static LinkResult Link(IReadOnlyList<ShmoObject> objects, string entry = "answers", int arity = 1,
        bool undefined = false, bool il = false, IReadOnlyList<ShmoObject>? archive = null)
        => ShmoLinker.Link(new LinkConfig
        {
            Objects = objects,
            Libraries = archive is null ? Array.Empty<LinkLibrary>() : new[] { new LinkLibrary("deps.shum", archive) },
            EntryPoints = new[] { new PredicateRef(entry, arity) },
            AllowUndefined = undefined,
            IncludeCompiledIl = il,
            StripWam = il,
        });

    private static PrologEngine Loaded(LinkResult link)
    {
        Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(link.Bytes!));
        return e;
    }

    private static void Answers(PrologEngine e)
        => Assert.Equal("yes", e.Query($"answers(L), (L == {Expected} -> R = yes ; R = L).")["R"]!.ToString());

    [Fact]
    public void Consulted()
    {
        var e = new PrologEngine();
        e.ConsultFile(Files()[0]);
        Answers(e);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinkedFromObjects(bool il) => Answers(Loaded(Link(Apart(Files()), il: il)));

    [Fact]
    public void LinkedByConsulting()
        => Answers(Loaded(Link(ByConsult(Files()[0]))));

    [Fact]
    public void AnArchiveLoadedAsItIs()
    {
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(Librarian.CreateArchive(Apart(Files()).Select(o =>
            new BundleArchiveMember(o.ModuleName + ".shmo", ShmoWriter.ToBytes(o))).ToList())));
        Answers(e);
    }

    // The modules the program imports, taken from an archive: what a module
    // imports brings the member that has it, one that re-exports too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinkedFromAnArchive(bool il)
    {
        List<ShmoObject> objects = Apart(Files());
        Answers(Loaded(Link(objects.Take(1).ToList(), il: il, archive: objects.Skip(1).ToList())));
    }

    // A module that calls what no file defines is linked with undefined names
    // allowed: the rest of the program is as it was.
    [Fact]
    public void WithNoBytecode_AnUndefinedCallLosesNothingElse()
    {
        const string main = @"
            :- public go/1.
            t(G, R) :- catch((G -> R = yes ; R = no), error(E, _), R = E).
            go(R) :- t(true, R), absent(R), t(true, R).
            ";
        var e = Loaded(Link(Apart(new[] { Write("nlu", main) }), "go", undefined: true, il: true));
        Assert.True(e.Query("catch(go(_), error(existence_error(procedure, P), _), true), P == absent/1.").Success);
    }

    // The error is as ISO has it in any module; its second argument says whose
    // the predicate is.
    [Theory]
    [InlineData("nls", "")]
    [InlineData("nls", "nls:")]
    [InlineData("user", "")]
    public void AnErrorAboutAPredicate_SaysItsModule(string module, string call)
    {
        var e = new PrologEngine();
        e.ConsultFile(Write("nls", (module == "user" ? "" : ":- module(nls, [try/2]).\n") + @"
            own(1).
            absent(X) :- no_such(X).
            try(add, E) :- catch(assertz(own(2)), E, true).
            try(remove, E) :- catch(retract(own(1)), E, true).
            try(abolish, E) :- catch(abolish(own/1), E, true).
            try(builtin, E) :- catch(assertz(atom_length(1, 2)), E, true).
            try(call, E) :- catch(absent(_), E, true).
            try(goal, E) :- G = no_such(_), catch(G, E, true).
            try(none, E) :- G = none:no_such(_), catch(G, E, true).
            "));
        void Gives(string how, string error) => Assert.Equal(error,
            e.Query($"{call}try({how}, E), with_output_to(atom(A), writeq(E)).")["A"]!.ToString()!.Trim('\''));
        Gives("add", $"error(permission_error(modify,static_procedure,own/1),{module}:assertz/1)");
        Gives("remove", $"error(permission_error(modify,static_procedure,own/1),{module}:retract/1)");
        Gives("abolish", $"error(permission_error(modify,static_procedure,own/1),{module}:abolish/1)");
        // A module may have a predicate of that name of its own.
        if (module == "user")
            Gives("builtin", "error(permission_error(modify,static_procedure,atom_length/2),assertz/1)");
        Gives("call", $"error(existence_error(procedure,no_such/1),{module}:no_such/1)");
        Gives("goal", $"error(existence_error(procedure,no_such/1),{module}:no_such/1)");
        Gives("none", "error(existence_error(procedure,none:no_such/1),none:no_such/1)");
    }

    // What the module does not define, import or assert is undefined, with the
    // file that has one named.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANameOfAnotherFile_IsReported(bool byConsult)
    {
        string[] files = Files(Mod.Replace("us2/1", "us2/1, get2/1, get3/1")
            + "\nget2(X) :- helper(X).\nget3(X) :- nowhere(X).\n",
            Main + "\ngo(X) :- nlm:get2(X), nlm:get3(X).\n");
        IReadOnlyList<ShmoObject> objects = byConsult
            ? ByConsult(files[0]) : Apart(files);
        var link = Link(objects, "go");
        Assert.False(link.Success);
        var errors = link.Diagnostics.Where(d => d.Severity == LinkSeverity.Error).Select(d => d.Message).ToList();
        Assert.Contains(errors, m => m.Contains("helper/1") && m.Contains("user:helper(...)"));
        Assert.Contains(errors, m => m.Contains("nowhere/1") && !m.Contains("user:"));
        Assert.Equal(2, errors.Count);
        var e = Loaded(Link(objects, "go", undefined: true));
        Assert.True(e.Query("catch(go(_), error(existence_error(procedure, helper/1), _), true).").Success);
    }

    // Two files keep a predicate of that name to themselves: neither is user's.
    [Fact]
    public void ACallQualifiedWithUser_ToTwo_IsReported()
    {
        string[] files = Files();
        Write("nll", Lib + "\nhelper(l).\n");
        var link = Link(Apart(files));
        Assert.False(link.Success);
        Assert.Contains(link.Diagnostics, d => d.Message.Contains("user:helper/1") && d.Message.Contains("'nll'"));
    }

    [Fact]
    public void ACallQualifiedWithUser_ToNothing_IsReported()
    {
        string[] files = Files(Mod + "\nlost(X) :- user:nowhere(X).\n", Main + "\ngo(X) :- nlm:lost(X).\n");
        var link = Link(Apart(files), "go");
        Assert.False(link.Success);
        Assert.Contains(link.Diagnostics, d => d.Message.Contains("user:nowhere/1"));
    }

    // One each: the registry is the process's, and a link made after the
    // registration knows the predicate.
    public sealed partial class Host
    {
        [PrologPredicate("of_the_host_a/1")]
        public static int A() => 42;
        [PrologPredicate("of_the_host_b/1")]
        public static int B() => 42;
    }

    public sealed partial class LateHost
    {
        [PrologPredicate("of_the_host_c/1")]
        public static int C() => 42;
        [PrologPredicate("of_the_host_d/1")]
        public static int D() => 42;
    }

    // The link does not know what the host registers, before the load or after it.
    [Fact]
    public void APredicateOfTheHost_IsFoundFromAModule()
    {
        var links = new List<(LinkResult Link, bool Before)>();
        foreach (var (name, il, before) in new[]
            { ("a", false, true), ("b", true, true), ("c", false, false), ("d", true, false) })
        {
            string mod = Write("nlh", $":- module(nlh, [h/1, h2/1]).\nh(X) :- of_the_host_{name}(X).\nh2(X) :- maplist(of_the_host_{name}, [X]).\n");
            string main = Write("nlhm", $":- use_module(nlh).\n:- public go/3.\ngo(X, Y, Z) :- h(X), h2(Y), of_the_host_{name}(Z).\n");
            links.Add((Link(Apart(new[] { main, mod }), "go", 3, undefined: true, il: il), before));
        }
        foreach (var (link, before) in links)
        {
            Assert.True(link.Success);
            var e = new PrologEngine();
            if (before) e.RegisterPredicates(new Host());
            e.LoadBundle(BundleReader.FromBytes(link.Bytes!));
            if (!before) e.RegisterPredicates(new LateHost());
            for (int i = 0; i < 3; i++) Assert.True(e.Query("go(42, 42, 42).").Success);
        }
    }

    // Delayed goals in a linked program run in the module that wrote them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADelayedGoal_RunsInItsModule(bool il)
    {
        string main = Write("nld", """
            :- use_module(library(coroutining)).
            :- public go/1.
            w(X, L) :- L = [X | _].
            go([A, B, C, D]) :-
                freeze(X, w(X, A)), X = 1,
                when(nonvar(Y), w(Y, B)), Y = 2,
                when((nonvar(Z) ; ground(V)), w(V, C)), V = 3,
                G = freeze(U, w(U, D)), call(G), U = 4, Z = 0.
            """);
        var e = Loaded(Link(Apart(new[] { main }), "go", il: il));
        for (int i = 0; i < 3; i++) Assert.True(e.Query("go([[1 | _], [2 | _], [3 | _], [4 | _]]).").Success);
    }
}
