using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-056: a goal or a closure handed to a meta-predicate of another
/// module runs in the module that wrote it, although the meta-predicate's own
/// module defines a predicate of the same name, and however the program was
/// put together: consulted, linked from objects compiled apart, loaded as an
/// archive, or attached to a library.</summary>
public sealed class ClosureKeepsItsModuleTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"shum-closure-{Guid.NewGuid():N}")).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // A predicate with a builtin's name too.
    private const string Metas = @":- module(ckm, [run_it/1, run_with/2]).
:- meta_predicate run_it(0), run_with(1, ?).
run_it(G) :- call(G).
run_with(C, X) :- call(C, X).
place(ckm).
between(_, _, ckm).
";
    private const string Client = @":- module(ckc, [c1/1, c2/1, c3/1, c4/1]).
:- use_module(ckm).
place(ckc).
only(ckc).
c1(X) :- run_it(place(X)).
c2(X) :- run_with(place, X).
c3(X) :- run_it(only(X)).
c4(X) :- run_it(between(1, 1, X)).
";
    private const string Program = @":- public answers/1.
:- use_module(ckm).
:- use_module(ckc).
place(user).
u1(X) :- run_it(place(X)).
u2(X) :- run_with(place, X).
u3(X) :- run_it((place(X), true)).
u4(X) :- run_it(between(1, 1, X)).
u5(X) :- G = place(X), run_it(G).
u6(X) :- findall(Y, run_it(place(Y)), [X]).
u7(X) :- run_it(run_with(place, X)).
answers([A, B, C, D, E, F, G, H, I, J, K]) :-
    c1(A), c2(B), c3(C), c4(D), u1(E), u2(F), u3(G), u4(H), u5(I), u6(J), u7(K).
";
    private const string Expected = "[ckc,ckc,ckc,1,user,user,user,1,user,user,user]";

    private static readonly PredicateRef Entry = new("answers", 1);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_dir, name + ".pl");
        File.WriteAllText(path, text);
        return path;
    }

    private List<ShmoObject> Objects(ShmoBuildMode mode = ShmoBuildMode.Release) => new()
    {
        ShmoCompiler.CompileFile(Write("ckmain", Program), mode),
        ShmoCompiler.CompileFile(Write("ckc", Client), mode),
        ShmoCompiler.CompileFile(Write("ckm", Metas), mode),
    };

    private static byte[] Archive(IEnumerable<ShmoObject> objects)
        => Librarian.CreateArchive(objects.Select(o =>
            new BundleArchiveMember(o.ModuleName + ".shmo", ShmoWriter.ToBytes(o))).ToList());

    private static void Answers(PrologEngine e)
    {
        for (int i = 0; i < 3; i++)
        {
            Assert.True(e.Query("answers(L).").Success);
            Assert.True(e.Query($"answers(L), L == {Expected}.").Success);
        }
    }

    private static PrologEngine Loaded(Bundle bundle)
    {
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(BundleWriter.ToBytes(bundle)));
        return e;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Consulted(bool il)
    {
        Write("ckm", Metas);
        Write("ckc", Client);
        var e = new PrologEngine();
        e.IlPromotion.Threshold = il ? 1 : 0;
        e.ConsultFile(Write("ckmain", Program));
        Answers(e);
        if (!il) return;
        Assert.True(e.IlPromotion.WaitForPendingPromotions(30_000));
        Answers(e);
    }

    [Theory]
    [InlineData(ShmoBuildMode.Release, false, false)]
    [InlineData(ShmoBuildMode.Release, true, false)]
    [InlineData(ShmoBuildMode.Release, true, true)]
    [InlineData(ShmoBuildMode.Debuggable, false, false)]
    [InlineData(ShmoBuildMode.Debuggable, true, false)]
    public void LinkedFromObjects(ShmoBuildMode mode, bool strip, bool il)
    {
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = Objects(mode),
            EntryPoints = new[] { Entry },
            StripSource = strip,
            StripWam = il,
        });
        Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
        Answers(Loaded(link.Bundle!));
    }

    [Fact]
    public void AnArchiveLoadedAsItIs()
        => Answers(Loaded(BundleReader.FromBytes(Archive(Objects()))));

    [Fact]
    public void LinkedAgainstALibrary()
    {
        var objects = Objects();
        string path = Path.Combine(_dir, "cklib.shum");
        File.WriteAllBytes(path, Archive(objects.Skip(1)));
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = objects.Take(1).ToList(),
            EntryPoints = new[] { Entry },
            DynamicLibraries = new[] { new LinkDynamicLibrary("cklib", BundleReader.ReadFromFile(path)) },
        });
        Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
        string program = Path.Combine(_dir, "ckprog.shum");
        File.WriteAllBytes(program, BundleWriter.ToBytes(link.Bundle!));
        var e = new PrologEngine();
        e.LoadBundle(program);
        Answers(e);
    }

    // Public by a directive and not by an export list: called by name.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APublicMetaPredicateCalledByName(bool linked)
    {
        const string metas = @":- module(ckp).
:- public ckp_run/1.
:- meta_predicate(ckp_run(0)).
ckp_run(G) :- call(G).
place(ckp).
";
        const string program = "place(user).\nanswer(X) :- ckp_run(place(X)).\n";
        PrologEngine e;
        if (linked)
        {
            var link = ShmoLinker.Link(new LinkConfig
            {
                Objects = new[]
                {
                    ShmoCompiler.CompileFile(Write("ckpmain", program)),
                    ShmoCompiler.CompileFile(Write("ckp", metas)),
                },
                EntryPoints = new[] { new PredicateRef("answer", 1) },
            });
            Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
            e = Loaded(link.Bundle!);
        }
        else
        {
            e = new PrologEngine();
            // The caller first: it is compiled again when the module comes.
            e.ConsultFile(Write("ckpmain", program));
            e.ConsultFile(Write("ckp", metas));
        }
        Assert.True(e.Query("answer(X), X == user.").Success);
        e.ConsultString("place(later).");
        if (linked) Assert.True(e.Query("ckp_run(place(X)), X == later.").Success);
    }

    [Fact]
    public void ABundleSaysWhatIsAMetaPredicate()
    {
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = Objects(), EntryPoints = new[] { Entry }, StripSource = true,
        });
        var e = Loaded(link.Bundle!);
        Assert.True(e.Query("predicate_property(ckm:run_it(_), meta_predicate(M)), M == run_it(0).").Success);
        // A program consulted after the bundle, and a goal made at run time.
        e.ConsultFile(Write("ckafter", ":- use_module(ckm).\nplace(after).\nlater(X) :- run_with(place, X).\n"));
        Assert.True(e.Query("later(X), X == after.").Success);
        Assert.True(e.Query("G = run_it(place(X)), call(G), X == after.").Success);
    }

    [Fact]
    public void AModulesOwnCallIsNotTouched()
    {
        Write("ckm", Metas + "inside(X) :- run_it(place(X)).\n");
        var e = new PrologEngine();
        e.ConsultFile(Path.Combine(_dir, "ckm.pl"));
        Assert.True(e.Query("ckm:inside(X), X == ckm.").Success);
    }

    // A link compiles a debug object again from its clauses, which know where
    // they were read, an included file's too.
    [Fact]
    public void ADebugObjectWithAnIncludedFileIsLinked()
    {
        Write("ckinc", "u1(X) :-\n  run_it(place(X)).\n");
        string text = ":- use_module(ckm).\n:- include(ckinc).\nplace(user).\nanswer(X) :-\n  u1(X).\n";
        var objects = new[]
        {
            ShmoCompiler.CompileFile(Write("ckimain", text), ShmoBuildMode.Debuggable),
            ShmoCompiler.CompileFile(Write("ckm", Metas), ShmoBuildMode.Debuggable),
        };
        var link = ShmoLinker.Link(new LinkConfig
        {
            Objects = objects, EntryPoints = new[] { new PredicateRef("answer", 1) },
        });
        Assert.True(link.Success, string.Join("; ", link.Diagnostics.Select(d => d.Message)));
        Assert.Equal(Stops(objects[0].Bytecode), Stops(link.Bundle!.Entries.Single(
            e => e.ModuleName == objects[0].ModuleName).CompiledBytecode!));
    }

    private static List<string> Stops(byte[] bytecode)
    {
        var stops = new List<string>();
        foreach (var p in CompiledModuleCodec.Decode(bytecode).Predicates)
            foreach (var s in p.DebugStops)
            {
                var site = Shumway.Core.DebugSiteTable.Get(s.SiteId);
                stops.Add($"{Shumway.Core.DebugSiteTable.FileName(site.FileId)}:{site.Line}:{site.Column}");
            }
        stops.Sort(StringComparer.Ordinal);
        Assert.NotEmpty(stops);
        return stops;
    }
}
