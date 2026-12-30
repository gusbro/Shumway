using System;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A text loaded over a linked file without <c>module/2</c> (ADR-056,
/// amendment): the linked code goes on calling its own predicates, running or
/// called later, and what is loaded is apart from them. With <c>module/2</c> the
/// load replaces the module.</summary>
public sealed class LoadOverLinkedProgramTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shumway-over-linked-{Guid.NewGuid():N}");

    public LoadOverLinkedProgramTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    public enum Link { Plain, Stripped, Compiled }

    private string Write(string name, string text)
    {
        string path = Path.Combine(_dir, name + ".pl").Replace('\\', '/');
        File.WriteAllText(path, text);
        return path;
    }

    private static PrologEngine Linked(Link how, params (string Name, string Text)[] files)
    {
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = files.Select(f => ShmoCompiler.CompileSource(f.Text, f.Name, ShmoBuildMode.Release)).ToArray(),
            EntryPoints = new[] { new PredicateRef("main", 0) },
            StripSource = how == Link.Stripped,
            IncludeCompiledIl = how == Link.Compiled,
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(linked.Bytes!));
        e.PromoteBareBundleModulesToUser();
        return e;
    }

    private static string Says(PrologEngine e, string goal)
    {
        var said = new StringWriter();
        e.Out = said;
        Assert.True(e.Query(goal).Success, goal);
        return said.ToString().Replace("\r", "").Replace("\n", " ").Trim();
    }

    [Theory]
    [InlineData(Link.Plain, "")]
    [InlineData(Link.Stripped, "")]
    [InlineData(Link.Compiled, "")]
    [InlineData(Link.Plain, ":- public r/0.")]
    [InlineData(Link.Stripped, ":- public r/0.")]
    [InlineData(Link.Compiled, ":- public r/0.")]
    public void TheLinkedCodeGoesOnCallingItsOwn(Link how, string declared)
    {
        string text = Write("text", declared + @"
            r :- s.
            s :- write(new).
            t :- r.
            ");
        var e = Linked(how, ("prog", @"
            :- public main/0.
            " + declared + @"
            main :- r, reconsult('" + text + @"'), write(' then '), r.
            r :- s.
            s :- write(old).
            "));
        // The clause that loads the text is running, and is called again after.
        Assert.Equal("old then old", Says(e, "main."));
        Assert.Equal("old then old", Says(e, "main."));
        Assert.Equal("new", Says(e, "r."));
        Assert.Equal("new", Says(e, "G = r, call(G)."));
        Assert.Equal("new", Says(e, "t."));
        Assert.Equal("new", Says(e, $"reconsult('{text}'), r."));
    }

    [Theory]
    [InlineData(Link.Plain)]
    [InlineData(Link.Stripped)]
    public void WithAModuleDirective_TheLoadReplacesTheModule(Link how)
    {
        const string Module = ":- module(m, [r/0]).\nr :- s.\n";
        string text = Write("m", Module + "s :- write(new).\n");
        var e = Linked(how,
            ("m", Module + "s :- write(old).\n"),
            ("prog", ":- public main/0.\n:- use_module(m).\nmain :- r.\n"));
        Assert.Equal("old", Says(e, "main."));
        Assert.Equal("new", Says(e, $"reconsult('{text}'), main."));
        Assert.Equal("new", Says(e, "main."));
    }

    [Fact]
    public void APublicOfAnotherConsultedModule_IsStillRefused()
    {
        var e = new PrologEngine();
        e.ConsultString(":- module(one).\n:- public r/0.\nr.\n");
        var refused = Assert.ThrowsAny<Exception>(() => e.ConsultString(":- public r/0.\nr.\n"));
        Assert.Contains("r/0 is declared public in module 'one'", refused.Message);
    }

    // The prelude is linked code too: what calls it there goes on with it.
    [Fact]
    public void APublicOfTheLibrary_IsTheTextsOwn()
    {
        var e = new PrologEngine();
        e.ConsultString(":- public select/3.\nselect(a, b, mine).\n");
        Assert.True(e.Query("select(a, b, X), X == mine.").Success);
        Assert.True(e.Query("findall(X-Y, select(X, [1, 2], Y), L), L == [].").Success);
    }

    [Fact]
    public void Listing_ShowsTheOneTheNameCalls()
    {
        string text = Write("text", "r :- s, write(loaded).\ns.\n");
        var e = Linked(Link.Plain, ("prog", @"
            :- public main/0.
            main :- r.
            r :- s, write(linked).
            s.
            "));
        Assert.Contains("write(linked)", Says(e, "listing(r)."));
        Assert.True(e.Query($"reconsult('{text}').").Success);
        foreach (string name in new[] { "r", "r/0", "user:r" })
            Assert.Equal("r :-     s,     write(loaded).", Says(e, $"listing({name})."));
        string linked = Says(e, "listing(prog:r/0).");
        Assert.Contains("write(linked)", linked);
        Assert.DoesNotContain("write(loaded)", linked);
        string all = Says(e, "listing.");
        Assert.Equal(all.IndexOf("write(linked)"), all.LastIndexOf("write(linked)"));
        Assert.Equal(all.IndexOf("write(loaded)"), all.LastIndexOf("write(loaded)"));
        Assert.Contains("write(linked)", all);
        Assert.Contains("write(loaded)", all);
    }

    [Fact]
    public void Listing_OfAModule_ShowsThatModulesOnly()
    {
        string m = Write("m", ":- module(m, [go/0]).\n:- dynamic d/1.\ngo :- h.\nh :- write(in_m).\nd(in_m).\n");
        var e = new PrologEngine();
        e.ConsultString($":- use_module('{m}').\n:- dynamic d/1.\nh :- write(in_user).\nd(in_user).\n");
        foreach (string name in new[] { "h", "h/0", "d", "d/1" })
        {
            string user = Says(e, $"listing({name}).");
            Assert.Equal(name.StartsWith("d"), user.StartsWith(":- dynamic d/1. "));
            Assert.Contains("in_user", user);
            Assert.DoesNotContain("in_m", user);
            string module = Says(e, $"listing(m:{name}).");
            Assert.Contains("in_m", module);
            Assert.DoesNotContain("in_user", module);
        }
        Assert.Contains("go :-", Says(e, "listing(go)."));
    }
}
