# Parallel runner for the Embedding test suite: one build, then N dotnet-test
# PROCESSES with disjoint class-prefix filters running concurrently.
#
# Process-level parallelism is the sanctioned way to parallelize this suite:
# the in-process xUnit parallelization is deliberately disabled
# (AssemblyInfo.cs - the engine's global AtomTable/FunctorTable are
# process-wide), but separate PROCESSES each get their own statics, so the
# constraint disappears by construction. Cross-process resources were audited:
# temp files are GUID-named (the two fixed dirs live in different classes, so
# disjoint class partitions never collide) and the DAP tests bind port 0
# (ephemeral).
#
# Usage:
#   powershell -File tests/test-embedding-parallel.ps1            # routine gate (Category!=Slow)
#   powershell -File tests/test-embedding-parallel.ps1 -Areas il,bundle   # + the Slow tests of those areas
#   powershell -File tests/test-embedding-parallel.ps1 -Full      # every Slow test: before a merge, and in CI
#   powershell -File tests/test-embedding-parallel.ps1 -MaxParallel 3   # at most 3 at once
#
# The partitions are class-name-prefix buckets, hand-balanced from the
# per-class timing analysis (2026-07-27). Rebalance by moving prefixes if a
# bucket's wall time drifts far from the others (each log ends with its
# bucket's Duration).

param(
    [switch] $Full,
    # Comma-separated Area traits whose Slow tests run too (tests/gate.ps1
    # passes the areas a change touches).
    [string] $Areas = '',
    # The suite is multi-targeted (netfx-target branch): without an explicit
    # framework a bare `dotnet test` would run BOTH flavors of every bucket.
    [string] $Framework = 'net10.0',
    # net48 only: 'x86' / 'x64' forces the testhost bitness (empty = default).
    [string] $Platform = '',
    # Debug by default, which is what a working tree is usually built as.
    # CI passes Release: that is the configuration that ships, and the IL
    # compiler emits DIFFERENT code in the two (the DbgCheck_* markers live
    # under `#if DEBUG`), so a Debug-only gate never sees the IL that runs.
    [string] $Configuration = 'Debug',
    # At most this many test processes at once, 0 for all of them: a machine
    # short of memory runs the buckets in waves.
    [int] $MaxParallel = 0,
    # Collect a crash dump when a test HOST dies (as opposed to a test
    # failing). The net48 lanes have done this intermittently and the logs say
    # only that the process went away — a dump is the one artifact that says
    # where. Off by default, and off in CI: on .NET Framework the dump comes
    # from procdump attached to the host as a debugger, which stops the host
    # at every first-chance exception and starves on a saturated machine.
    # For a crash that reproduces, on a machine with cores to spare.
    [switch] $CrashDumps
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root 'tests/Shumway.Tests.Embedding'
$logDir = Join-Path $root 'TestResults/parallel'
New-Item -ItemType Directory -Force $logDir | Out-Null
Remove-Item (Join-Path $logDir '*.log') -Force -ErrorAction SilentlyContinue

# Disjoint partitions over FullyQualifiedName (class prefixes). The last
# bucket is the complement of the others, so every test runs exactly once.
# Balanced empirically (contended per-bucket durations printed per run): the
# debugger family (Adr035/036 - real-time waits, sockets, spawned processes)
# rides alone; the engine ADRs and chunk families pad the lighter buckets.
# Each partition expression is fully parenthesized BEFORE the Slow exclusion
# is AND-ed on ('&' binds tighter than '|' in vstest filters).
# Everything the named buckets leave, split by the first letter of the class
# (2026-09-30 timing: one bucket of it ran 9-10 minutes while the others
# finished in under two). A letter matches the class right after the
# namespace, never a method. Two families ride with the named buckets, which
# are light in test time: Quads* with ch23-ph and Clp* with dbg36+.
$rest = "(FullyQualifiedName!~.Adr0)&(FullyQualifiedName!~.Chunk1)&(FullyQualifiedName!~.Chunk2)&(FullyQualifiedName!~.Chunk3)&(FullyQualifiedName!~.Phase)&(FullyQualifiedName!~Embedding.Quads)&(FullyQualifiedName!~Embedding.Clp)"
function Letters([string] $l) {
    ($l.ToCharArray() | ForEach-Object { "(FullyQualifiedName~Embedding.$_)" }) -join '|'
}
$parts = @(
    @{ Name = 'dbg35';   Expr = "(FullyQualifiedName~.Adr035)" },
    @{ Name = 'dbg36+';  Expr = "(FullyQualifiedName~.Adr036)|((FullyQualifiedName~.Adr0)&(FullyQualifiedName!~.Adr035))|(FullyQualifiedName~.Chunk1)|(FullyQualifiedName~Embedding.Clp)" },
    @{ Name = 'ch23-ph'; Expr = "(FullyQualifiedName~.Chunk2)|(FullyQualifiedName~.Chunk3)|(FullyQualifiedName~.Phase)|(FullyQualifiedName~Embedding.Quads)" },
    @{ Name = 'rest-ac'; Expr = "$rest&($(Letters 'ABC'))" },
    @{ Name = 'rest-di'; Expr = "$rest&($(Letters 'DEFGHI'))" },
    @{ Name = 'rest-jp'; Expr = "$rest&($(Letters 'JKLMNOP'))" },
    # The complement of the other three: Q to Z, and a class outside the
    # namespace, so every test still runs exactly once.
    @{ Name = 'rest-qz'; Expr = "$rest&(FullyQualifiedName!~Embedding.A)&(FullyQualifiedName!~Embedding.B)&(FullyQualifiedName!~Embedding.C)&(FullyQualifiedName!~Embedding.D)&(FullyQualifiedName!~Embedding.E)&(FullyQualifiedName!~Embedding.F)&(FullyQualifiedName!~Embedding.G)&(FullyQualifiedName!~Embedding.H)&(FullyQualifiedName!~Embedding.I)&(FullyQualifiedName!~Embedding.J)&(FullyQualifiedName!~Embedding.K)&(FullyQualifiedName!~Embedding.L)&(FullyQualifiedName!~Embedding.M)&(FullyQualifiedName!~Embedding.N)&(FullyQualifiedName!~Embedding.O)&(FullyQualifiedName!~Embedding.P)" }
)
# Two phases. The buckets run the PARALLEL population — in-process xUnit
# parallelism is on (AssemblyInfo: MaxParallelThreads=3), so each bucket
# process is itself a live multi-engine exercise. Classes that mutate
# process-wide state (Console.Error, env vars, cwd, ==-asserts on global
# counters) are tagged Concurrency=exclusive: their own process, beside the
# buckets, runs them one at a time (one xUnit collection). A process of their
# own is all they need; do not move them back after the buckets, where the
# longest of them adds its whole time to the run. Classes that need a machine
# with nothing else on it (wall-clock margins, JIT events) are tagged
# Concurrency=quiet and run alone, after everything else.
# Category=Aot is Native AOT's, which only its own check runs
# (tests/gate.ps1 -Level aot): out of every run here, -Full included.
$slow = '(Category!=Slow)'
foreach ($a in ($Areas -split ',')) { if ($a.Trim() -ne '') { $slow += "|(Area=$($a.Trim()))" } }
$base = if ($Full) { '(Category!=Aot)' } else { "($slow)&(Category!=Aot)" }
# The exclusive population in three processes: alone, its classes take three
# minutes, and one process beside the buckets took twice that, more than any
# bucket. LoadInAGoal* is a third of it.
$excl = "$base&(Concurrency=exclusive)"
$notLoads = '(FullyQualifiedName!~Embedding.LoadInAGoal)'
$buckets = @(
    @{ Name = 'excl-ac'; Filter = "$excl&$notLoads&($(Letters 'ABC'))" },
    @{ Name = 'excl-dz'; Filter = "$excl&$notLoads&(FullyQualifiedName!~Embedding.A)&(FullyQualifiedName!~Embedding.B)&(FullyQualifiedName!~Embedding.C)" },
    @{ Name = 'excl-ld'; Filter = "$excl&(FullyQualifiedName~Embedding.LoadInAGoal)" }
)
$buckets += foreach ($p in $parts) {
    @{ Name = $p.Name; Filter = "$base&($($p.Expr))&(Concurrency!=exclusive)&(Concurrency!=quiet)" }
}
$quietFilter = "$base&(Concurrency=quiet)"

$sw = [System.Diagnostics.Stopwatch]::StartNew()

# One build; the parallel runs are --no-build (concurrent builds of the same
# project would collide on the output tree).
# The net48 flavor only exists under the opt-in switch (Directory.Build.props).
$fxProps = @(); if ($Framework -eq 'net48') { $fxProps = @('-p:ShumwayNetFx=true') }

Write-Host "[parallel] building ($Configuration, $Framework)..."
dotnet build $proj -c $Configuration -f $Framework @fxProps --nologo -v q
if ($LASTEXITCODE -ne 0) { Write-Host '[parallel] BUILD FAILED'; exit 1 }

# --blame-crash makes vstest write a dump when the HOST dies. Kept as a flag
# rather than always-on: it changes how the host is launched (a procdump-style
# watcher attaches), and the point is to leave the ordinary gate alone.
$crashArgs = if ($CrashDumps) { @('--blame-crash', '--blame-crash-dump-type', 'full') } else { @() }

Write-Host "[parallel] launching $($buckets.Count) test processes..."
$procs = @()
foreach ($b in $buckets) {
    while ($MaxParallel -gt 0 -and
           @($procs | Where-Object { -not $_.Proc.HasExited }).Count -ge $MaxParallel) {
        Start-Sleep -Seconds 2
    }
    $log = Join-Path $logDir "$($b.Name).log"
    # STDERR too, and per bucket. Unredirected it lands in the caller's own
    # output with nothing to say which bucket it came from — and stderr is
    # where the interesting half goes: a host that CRASHES announces it there,
    # so a run could fail with every bucket reporting Passed and no way to tell
    # which process died. (Two files: PowerShell refuses to point both streams
    # at one path.)
    $errLog = Join-Path $logDir "$($b.Name).err.log"
    $p = Start-Process -FilePath 'dotnet' -PassThru -NoNewWindow `
        -RedirectStandardOutput $log -RedirectStandardError $errLog `
        -ArgumentList @(
            'test', $proj, '-c', $Configuration, '-f', $Framework, '--no-build', '--nologo'
            $fxProps
            '--filter', $b.Filter,
            '--blame-hang-timeout', '300s'
            $crashArgs
            if ($Platform -ne '') { '--', "RunConfiguration.TargetPlatform=$Platform" })
    # Cache the handle NOW: without this, .ExitCode reads $null after the
    # process exits (PS 5.1 Start-Process quirk) and $null -ne 0 is true.
    $null = $p.Handle
    $procs += @{ Bucket = $b.Name; Proc = $p; Log = $log; ErrLog = $errLog }
}

$failed = $false
foreach ($e in $procs) {
    $e.Proc.WaitForExit()
    $tail = (Get-Content $e.Log | Select-String -Pattern 'Passed!|Failed!' | Select-Object -Last 1)
    if ($null -eq $tail) { $tail = "(no summary - see $($e.Log))" }
    Write-Host ("[parallel] {0,-8} {1}" -f $e.Bucket, $tail)
    # Failure = nonzero exit OR no clean Passed! summary (covers a crashed run
    # whose exit code was lost).
    if (($e.Proc.ExitCode -ne 0) -or ("$tail" -notmatch 'Passed!')) {
        $failed = $true
        # Surface the failing test names right here.
        Get-Content $e.Log | Select-String -Pattern '^\s*Failed ' |
            ForEach-Object { Write-Host ("[parallel]   {0}" -f $_.Line.Trim()) }
        # A bucket can pass every test and still fail the run: the host dies on
        # its way out, after the summary. That is announced on stderr, so name
        # the bucket and quote it — otherwise the evidence is an abort notice in
        # the caller's output with nothing tying it to a process.
        if (Test-Path $e.ErrLog) {
            $crashLines = Get-Content $e.ErrLog |
                Select-String -Pattern 'Aborted|crashed|Fatal|Unhandled'
            if ($crashLines) {
                Write-Host ("[parallel]   {0}: exit {1}, and its stderr says:" -f $e.Bucket, $e.Proc.ExitCode)
                $crashLines | Select-Object -Last 5 |
                    ForEach-Object { Write-Host ("[parallel]     {0}" -f $_.Line.Trim()) }
            }
        }
    }
}

# Phase 2: the quiet population, alone on the machine, serially (they all
# share one xUnit collection). Runs only after every other process is done.
$exLog = Join-Path $logDir 'quiet.log'
# A failing test writes to stderr, and under 'Stop' the redirect turns that
# line into a terminating error: the script ended here, with no summary and
# no name of the test that failed.
$ErrorActionPreference = 'Continue'
dotnet test $proj -c $Configuration -f $Framework --no-build --nologo @fxProps `
    --filter $quietFilter --blame-hang-timeout 300s @crashArgs `
    @(if ($Platform -ne '') { @('--', "RunConfiguration.TargetPlatform=$Platform") }) *> $exLog
$exExit = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
$exTail = (Get-Content $exLog | Select-String -Pattern 'Passed!|Failed!' | Select-Object -Last 1)
if ($null -eq $exTail) { $exTail = "(no summary - see $exLog)" }
Write-Host ("[parallel] {0,-8} {1}" -f 'quiet', $exTail)
if (($exExit -ne 0) -or ("$exTail" -notmatch 'Passed!')) {
    $failed = $true
    Get-Content $exLog | Select-String -Pattern '^\s*Failed ' |
        ForEach-Object { Write-Host ("[parallel]   {0}" -f $_.Line.Trim()) }
}

$sw.Stop()
Write-Host ("[parallel] wall: {0:F0}s  (logs in {1})" -f $sw.Elapsed.TotalSeconds, $logDir)
if ($failed) { Write-Host '[parallel] RESULT: FAILED'; exit 1 }
Write-Host '[parallel] RESULT: PASSED'
exit 0
