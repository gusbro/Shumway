# Shumway

Shumway is a Prolog engine for .NET. It runs inside your application, on the managed heap, and compiles the predicates a program calls most to IL as it runs.

This package is the engine as a library: ISO Prolog, modules, attributed variables, coroutining, CLP(FD), CLP(R), tabling, and typed interop with C#.

## Use

A program and a query:

```csharp
using Shumway.Embedding;

var engine = new PrologEngine();
engine.ConsultString("parent(tom, bob). grandparent(X, Z) :- parent(X, Y), parent(Y, Z).");
foreach (var solution in engine.QueryAll("parent(tom, Who)."))
    Console.WriteLine(solution["Who"]);   // bob
```

A library the engine carries:

```csharp
engine.UseClpfd();
int x = engine.QueryFirst<int>("X #= 3 + 4.", "X");   // 7
```

A C# method as a predicate. The package brings the source generator that writes the bridge:

```csharp
public static partial class MyPredicates
{
    [PrologPredicate("inc/2")]      // inc(+X, -Y)
    public static int Inc(int x) => x + 1;
}

engine.RegisterPredicates(typeof(MyPredicates));
int y = engine.QueryFirst<int>("inc(41, Y).", "Y");   // 42
```

## Requirements

.NET 10 or later.

## Documentation

The guides, the predicate reference and the source are in the repository: https://github.com/gusbro/Shumway

The command line tools (the top level, the compiler, the linker, the debugger) are built from the repository. This package holds the library alone.

## Status

A version before 1.0: the API can change from one version to the next.

## License

MIT.
