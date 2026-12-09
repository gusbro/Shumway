using System;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary><c>shumway-link --native-exports</c>: what the native library has
/// to export for the blocks of the reached predicates, as the body of a
/// <c>.def</c> file's <c>EXPORTS</c> section. The C functions they call, the
/// string intrinsics aside, and the <c>extern</c> char arrays and char
/// pointers they name, marked <c>DATA</c> (ADR-022). Not what only an
/// unreached predicate or module uses, nor a global the program defines.</summary>
public sealed class LinkNativeExportsTests
{
    private const string Used = @"
        :- c.
        extern char shared_buf[];
        extern char *shared_name;
        extern char unused_buf[];
        extern char program_buf[];
        char own_buf[16];
        int fill_buf(char*);
        int name_len(char*);
        int never_called(int);
        :- prolog.
        :- public go/2.
        go(In, Out) :- atom(In), { 'MakeCString'(shared_buf, 64, &In); 'fill_buf'(shared_buf); 'MakePrologString'(shared_buf, &Out) }, step(Out).
        step(X) :- atom(X), { n: int; n = 'name_len'(shared_name); 'MakeCString'(own_buf, 16, &X); 'MakeCString'(program_buf, 16, &X) }.
        unreached(X) :- integer(X), { 'MakeCString'(unused_buf, 8, &X); 'never_called'(1) }.
        ";

    // Defines program_buf, which the other module names extern: the
    // program's, not the library's.
    private const string Unreached = @"
        :- c.
        char program_buf[32];
        int other_module_fn(int);
        :- prolog.
        :- public lone/1.
        lone(X) :- integer(X), { r: int; r = 'other_module_fn'(X) }.
        ";

    [Fact]
    public void TheListIsWhatTheBlocksInTheBundleUse()
    {
        var objects = new[] { ("used", Used), ("lone", Unreached) }.Select(m =>
        {
            var r = ShmoCompiler.TryCompileSource(m.Item2, m.Item1, arityCompat: true);
            Assert.True(r.Success, string.Join("; ", r.Errors));
            return r.Object!;
        }).ToArray();
        string path = Path.Combine(Path.GetTempPath(), "shumway-exports-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var linked = ShmoLinker.Link(new LinkConfig
            {
                Objects = objects,
                EntryPoints = new[] { new PredicateRef("go", 2) },
                NativeExportsPath = path,
            });
            Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
            Assert.Contains(linked.Diagnostics, d => d.Code == "native_exports");
            var lines = File.ReadAllLines(path).Where(l => !l.StartsWith(';')).ToArray();
            // unreached/1 is in a module that stays, and a goal built at run
            // time can call it: its block counts. The module nothing reaches
            // is dropped, and its block with it.
            Assert.Contains("lone", linked.UnreachableModules);
            Assert.Equal(new[]
            {
                "fill_buf", "name_len", "never_called", "shared_buf DATA", "shared_name DATA", "unused_buf DATA",
            }, lines);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
