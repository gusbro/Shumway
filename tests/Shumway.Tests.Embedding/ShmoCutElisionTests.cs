using System.Linq;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-030: a module compiled to an object has no redundant trailing
/// cut, as a consulted one has none, and the linker takes the object's code
/// as it is. A debuggable object keeps every cut.</summary>
public sealed class ShmoCutElisionTests
{
    // p/1's cut follows a comparison and prunes nothing; q/1's follows a call,
    // which can bind and wake a goal, so it stays (ADR-049 §5).
    private const string Program = @"
        :- public p/1, q/1.
        p(X) :- X > 0, !.
        q(X) :- r(X), !.
        r(1).
        r(2).
        ";

    private static bool HasCut(byte[] bytecode, string name, int arity)
    {
        var module = CompiledModuleCodec.Decode(bytecode);
        var pred = module.Predicates.Single(p =>
        {
            var (atomId, _) = FunctorTable.Lookup(p.FunctorId);
            string n = AtomTable.GetById(atomId)!.Name;
            return (n == name || n.EndsWith("$" + name)) && p.Arity == arity;
        });
        return Disassembler.Iterate(pred.Bytecode, 0, pred.Bytecode.Length)
            .Any(i => i.Mnemonic.Contains("cut"));
    }

    [Fact]
    public void AnObject_HasNoRedundantTrailingCut()
    {
        var obj = ShmoCompiler.CompileSource(Program, "m", ShmoBuildMode.Release);
        Assert.False(HasCut(obj.Bytecode, "p", 1), "p/1's cut prunes nothing");
        Assert.True(HasCut(obj.Bytecode, "q", 1), "q/1's cut follows a call");
    }

    [Fact]
    public void ADebuggableObject_KeepsEveryCut()
    {
        var obj = ShmoCompiler.CompileSource(Program, "m", ShmoBuildMode.Debuggable);
        Assert.True(HasCut(obj.Bytecode, "p", 1));
        Assert.True(HasCut(obj.Bytecode, "q", 1));
    }

    [Fact]
    public void TheLinker_TakesTheObjectsCodeAsItIs()
    {
        var obj = ShmoCompiler.CompileSource(Program, "m", ShmoBuildMode.Release);
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { obj },
            EntryPoints = new[] { new PredicateRef("p", 1), new PredicateRef("q", 1) },
            BakePrelude = false,
            IncludeCompiledIl = false,
        });
        Assert.True(linked.Success, string.Join("; ", linked.Diagnostics.Select(d => d.Message)));
        var entry = linked.Bundle!.Entries.Single(e => e.ModuleName == "m");
        Assert.Equal(obj.Bytecode, entry.CompiledBytecode);

        var engine = new PrologEngine();
        engine.LoadBundle(linked.Bundle!);
        Assert.True(engine.Query("p(1).").Success);
        Assert.False(engine.Query("p(0).").Success);
        Assert.True(engine.Query("findall(X, q(X), L), L == [1].").Success);
    }
}
