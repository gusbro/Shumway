using System.Text.RegularExpressions;
using Shumway.Embedding;
using Shumway.WebHost;

namespace Shumway.Tests.Wasm;

/// <summary>A session's engine reports as its CPU time the time the
/// session's thread spends working: the browser keeps no CPU time of its own.
/// Waiting is not work: for the next query, for input, or for the page to
/// paint output.</summary>
public sealed class SessionCpuTimeTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    // Each wait below is at least this long; the work around it takes a few
    // milliseconds, and a loaded machine leaves it far under Bound.
    private const int Wait = 1500;
    private const int Bound = 700;

    private readonly List<SessionHost> _hosts = new();

    public void Dispose()
    {
        foreach (SessionHost host in _hosts) Assert.True(host.CloseAll().Wait(Patience));
    }

    private sealed class Page : ISessionPage
    {
        public Action? OnAsk;
        public void Write(string text) { }
        public void WriteError(string text) { }
        public void AskForInput() => OnAsk?.Invoke();
        public void InitializationRunning(bool running) { }
    }

    // A page that never paints: what the engine writes stays unpainted.
    private sealed class StalledPageThread : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    private (HostSession Session, Page Page) Open(SynchronizationContext? pageThread = null)
    {
        var host = new SessionHost(pageThread, maxSessions: 1);
        _hosts.Add(host);
        var page = new Page();
        HostSession session = host.Create("s", page, _ => new PrologEngine());
        On(session, () => { session.StartEngine(); return true; });
        return (session, page);
    }

    private static T On<T>(HostSession session, Func<T> work)
    {
        Task<T> task = session.OnEngine(work);
        Assert.True(task.Wait(Patience), "the session's thread did not answer");
        return task.Result;
    }

    // The integers of R = v(...) in the first answer of the query. One term:
    // the top level shows two variables with one value as X = Y.
    private static long[] Answer(HostSession session, string query)
    {
        QueryStep step = On(session, () =>
        {
            session.StartQuery(query);
            QueryStep first = session.Next(200);
            session.EndRun();
            return first;
        });
        Assert.True(step.Kind is QueryStepKind.Solution or QueryStepKind.Last, $"{query}: {step.Text}");
        Match m = Regex.Match(step.Text, @"\bR = v\(([^)]*)\)");
        Assert.True(m.Success, $"R in {step.Text}");
        string[] parts = m.Groups[1].Value.Split(',');
        var values = new long[parts.Length];
        for (int i = 0; i < parts.Length; i++) values[i] = long.Parse(parts[i].Trim());
        return values;
    }

    private const string Clocks = "statistics(runtime, [T, _]), statistics(walltime, [W, _]), R = v(T, W).";

    [Fact]
    public void TheWorkOfAQuery_IsCounted()
    {
        var (session, _) = Open();
        var v = Answer(session, @"
statistics(runtime, [T0, _]), statistics(walltime, [W0, _]),
repeat, statistics(walltime, [W, _]), W - W0 >= 300, !,
statistics(runtime, [T1, _]), DR is T1 - T0, R = v(DR).");
        Assert.True(v[0] >= 290, $"300 ms of work counted as {v[0]} ms");
    }

    [Fact]
    public void TheTimeBetweenQueries_IsNotWork()
    {
        var (session, _) = Open();
        long[] before = Answer(session, Clocks);
        Thread.Sleep(Wait);
        long[] after = Answer(session, Clocks);
        Assert.True(after[1] - before[1] >= Wait);
        Assert.True(after[0] - before[0] < Bound,
            $"{after[0] - before[0]} ms of work while the session waited {after[1] - before[1]} ms");
    }

    [Fact]
    public void AReadThatWaits_IsNotWork()
    {
        var (session, page) = Open();
        page.OnAsk = () => Task.Run(async () =>
        {
            await Task.Delay(Wait);
            session.Input.Supply("x.");
        });
        var v = Answer(session, @"
statistics(runtime, [T0, _]), statistics(walltime, [W0, _]), read(_),
statistics(runtime, [T1, _]), statistics(walltime, [W1, _]),
DR is T1 - T0, DW is W1 - W0, R = v(DR, DW).");
        Assert.True(v[1] >= Wait);
        Assert.True(v[0] < Bound, $"{v[0]} ms of work while the read waited {v[1]} ms");
    }

    // Past PageOutput.HighWater each write waits for the page, which here
    // never paints: 14 writes over it wait about 1.5 s.
    [Fact]
    public void OutputWaitingForThePage_IsNotWork()
    {
        var (session, _) = Open(new StalledPageThread());
        On(session, () =>
        {
            session.TopLevel!.Consult(@"
fill :- N is 65536 - 6, length(L, N), maplist(=(0'a), L), atom_codes(A, L), write(A), flush_output.
");
            return true;
        });
        var v = Answer(session, @"
fill,
statistics(runtime, [T0, _]), statistics(walltime, [W0, _]),
forall(between(1, 20, _), (write(x), flush_output)),
statistics(runtime, [T1, _]), statistics(walltime, [W1, _]),
DR is T1 - T0, DW is W1 - W0, R = v(DR, DW).");
        Assert.True(v[1] >= 1000, $"the writes waited only {v[1]} ms");
        Assert.True(v[0] < Bound, $"{v[0]} ms of work while the output waited {v[1]} ms");
    }

    // The process's CPU time has a share spent in the kernel; a session's
    // work is all user time.
    [Fact]
    public void ASessionsEngine_ReadsTheSessionsClock()
    {
        var (session, _) = Open();
        Assert.Equal(0, Answer(session, "statistics(system_time, [S, _]), R = v(S).")[0]);
    }
}
