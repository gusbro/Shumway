using System.Text;
using Shumway.Compiler.Wasm;
using Shumway.Embedding;
using Shumway.WebHost;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>
/// A page that compiles the whole program after each consult answers from the
/// program consulted last: what a consult brings is part of the program before
/// the page's tick compiles it. And a query that is left with an answer shown is
/// over, its cleanup goals included.
/// </summary>
public sealed class ConsultAfterAnOpenQueryTests
{
    private sealed class Page : ISessionPage
    {
        private readonly StringBuilder _out = new();
        public string Out { get { lock (_out) return _out.ToString(); } }
        public void Write(string text) { lock (_out) _out.Append(text); }
        public void WriteError(string text) => Write(text);
        public void AskForInput() { }
    }

    // An engine that compiles the program in one batch, as the page's does.
    private static PrologEngine Boot()
    {
        var engine = new PrologEngine();
        IlPromotionStore store = engine.IlPromotion;
        store.Threshold = 0;
        var world = new DesktopWasmWorld();
        var env = new EngineWasmCompileEnv();
        var wasm = new WasmPromotionStore(store)
        {
            Threshold = 1,
            CompileAllOnConsult = true,
            Promoter = (pred, address) =>
            {
                try
                {
                    TieredEngine.InstallOne(world, new WasmGroupMember(pred, address,
                        store.FloatPoolProvider?.Invoke(pred.FunctorId),
                        store.ImagePoolProvider?.Invoke(pred.FunctorId)), env, store);
                    return new WasmTierDelegate(pred.FunctorId, world).Invoke;
                }
                catch (WasmCompileException) { return null; }
            },
            BatchPromoter = candidates =>
            {
                var good = new List<WasmGroupMember>();
                foreach (var (pred, address) in candidates)
                {
                    var member = new WasmGroupMember(pred, address,
                        store.FloatPoolProvider?.Invoke(pred.FunctorId),
                        store.ImagePoolProvider?.Invoke(pred.FunctorId));
                    try
                    {
                        WasmPredicateCompiler.CompileGroup(new List<WasmGroupMember> { member }, env);
                        good.Add(member);
                    }
                    catch (WasmCompileException e)
                    {
                        store.Wasm!.MarkUnpromotable(pred.FunctorId, e.Message);
                    }
                }
                if (good.Count == 0) return 0;
                TieredEngine.Install(world, good, env, store);
                foreach (var m in good)
                {
                    store.RegisterBoundDelegate(m.Predicate.FunctorId,
                        new WasmTierDelegate(m.Predicate.FunctorId, world).Invoke);
                    store.Wasm!.NoteInstalled(m.Predicate.FunctorId, m.Bias, m.Predicate);
                }
                return good.Count;
            },
        };
        wasm.StaleEvicted = world.Evict;
        wasm.ShadowRetired = world.Retire;
        wasm.LiveRefreshed = world.RefreshLiveAddresses;
        store.Wasm = wasm;
        return engine;
    }

    private sealed class Session : IDisposable
    {
        private readonly SessionHost _host = new(pageThread: null, maxSessions: 1);
        private readonly HostSession _session;
        public readonly Page Page = new();

        public Session()
        {
            _session = _host.Create("main", Page, _ => Boot());
            On(() => { _session.StartEngine(); return true; });
        }

        public void Dispose() => Assert.True(_host.CloseAll().Wait(TimeSpan.FromSeconds(60)));

        public T On<T>(Func<T> work) => _session.OnEngine(work).GetAwaiter().GetResult();

        public int Tick() => On(() => _session.Engine.IlPromotion.Wasm!.CompileAllTick(_session.Engine));

        public void Consult(string text)
        {
            On(() => { _session.StartConsult(); _session.TopLevel!.ReconsultBuffer(text); return true; });
            Tick();
        }

        // The page's steps: the tick runs after a query that ended, not after
        // an answer that waits.
        public string First(string query)
        {
            QueryStep step = On(() => { _session.StartQuery(query); return _session.Next(80); });
            if (step.Kind != QueryStepKind.Solution) Tick();
            return step.Text;
        }

        public void Leave() => _session.Cancel();

        public int TicksWorked() => On(() => _session.Engine.IlPromotion.Wasm!.BatchTicksWorked);

        public string Whole(string query)
        {
            string first = First(query);
            while (On(() => _session.Next(80)).Kind == QueryStepKind.Solution) { }
            Tick();
            return first;
        }
    }

    private static string Program(int n) => $"p(1).\np(2).\nv({n}).\nw(X) :- p(_), v(X).\n";

    [Theory]
    [InlineData("p(_), v(X).", "v({0}).")]
    [InlineData("p(_), v(X).", "v(X) :- X = {0}.")]
    [InlineData("w(X).", "v({0}).\nw(X) :- p(_), v(X).")]
    [InlineData("w(X).", "v(X) :- X = {0}.\nw(X) :- p(_), v(X).")]
    public void TheNextQuerySeesTheEditedText(string query, string edited)
    {
        using var session = new Session();
        for (int n = 1; n <= 6; n++)
        {
            session.Consult("p(1).\np(2).\n" + string.Format(edited, n) + "\n");
            Assert.Contains($"X = {n}", session.First(query));
            session.Leave();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoConsultsInARowLeaveTheSecond(bool inAGoal)
    {
        using var session = new Session();
        string path = Path.Combine(Path.GetTempPath(), "shumway-tick-" + Guid.NewGuid().ToString("N") + ".pl");
        try
        {
            for (int n = 1; n <= 8; n++)
            {
                if (inAGoal)
                {
                    File.WriteAllText(path, Program(n));
                    session.Whole($"reconsult('{path.Replace('\\', '/')}').");
                }
                else session.Consult(Program(n));
                if (n % 2 == 1) continue;
                Assert.Contains($"X = {n}", session.Whole("v(X)."));
                Assert.Contains($"X = {n}", session.Whole("w(X)."));
            }
        }
        finally { File.Delete(path); }
    }

    // A tick with nothing new to look at stays a comparison.
    [Fact]
    public void ATickWithNothingNewDoesNothing()
    {
        using var session = new Session();
        session.Consult(Program(1));
        session.Whole("w(X).");
        int before = session.TicksWorked();
        for (int i = 0; i < 3; i++) { session.Whole("w(X)."); session.Tick(); }
        Assert.Equal(before, session.TicksWorked());
    }

    [Fact]
    public void AQueryThatIsLeftRunsItsCleanup()
    {
        using var session = new Session();
        Assert.Contains("X = 1", session.First(
            "setup_call_cleanup(true, member(X, [1, 2]), (write(cleaned_up), nl))."));
        Assert.DoesNotContain("cleaned_up", session.Page.Out);
        session.Leave();
        session.First("true.");
        Assert.Contains("cleaned_up", session.Page.Out);
    }

    [Fact]
    public void AQueryThatReplacesAnotherEndsIt()
    {
        using var session = new Session();
        session.First("setup_call_cleanup(true, member(X, [1, 2]), (write(cleaned_up), nl)).");
        session.First("true.");
        Assert.Contains("cleaned_up", session.Page.Out);
    }
}
