# The NuGet package, as an application takes it from a feed.
#
#   powershell -File tests/test-package.ps1                               # pack, check, run on net10.0
#   powershell -File tests/test-package.ps1 -Suffix preview.1             # the version with a prerelease suffix
#   powershell -File tests/test-package.ps1 -Frameworks net10.0,net11.0   # an application of each
#
# Packs build/Shumway.Package into -Output, checks the files the package
# holds, and builds and runs tests/Shumway.Smoke.Package against it. The
# application is built in a directory outside the repository, with a package
# cache of its own: no Directory.Build.props, no global.json and no project
# reference reach it, and the engine it runs is the one in the package just
# packed, never an earlier package of the same version the machine kept.
param(
    [string] $Suffix = '',
    [string[]] $Frameworks = @('net10.0'),
    [string] $Output = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ($Output -eq '') { $Output = Join-Path $root 'artifacts/package' }
# `powershell -File` hands a list over as one string.
$Frameworks = @($Frameworks | ForEach-Object { $_ -split ',' } | Where-Object { $_ -ne '' })
$failed = $false

# What the package holds, besides what NuGet writes for itself.
$expected = @(
    'README.md',
    'analyzers/dotnet/cs/Shumway.SourceGen.dll',
    'lib/net10.0/Shumway.Builtins.dll',
    'lib/net10.0/Shumway.Compiler.Il.dll',
    'lib/net10.0/Shumway.Compiler.dll',
    'lib/net10.0/Shumway.Core.dll',
    'lib/net10.0/Shumway.Embedding.dll',
    'lib/net10.0/Shumway.Interpreter.dll',
    'lib/net10.0/Shumway.Libraries.dll'
) | Sort-Object

New-Item -ItemType Directory -Force $Output | Out-Null
Get-ChildItem $Output -Filter 'Shumway.*.nupkg' | Remove-Item -Force

'[package] packing (Release)...'
$packArgs = @('pack', (Join-Path $root 'build/Shumway.Package'), '-c', 'Release', '-o', $Output, '--nologo', '-v', 'q')
if ($Suffix -ne '') { $packArgs += "-p:ShumwayPackageSuffix=$Suffix" }
& dotnet @packArgs
if ($LASTEXITCODE -ne 0) { '[package] RESULT: FAILED (pack)'; exit 1 }

$packages = @(Get-ChildItem $Output -Filter 'Shumway.*.nupkg')
if ($packages.Count -ne 1) { "[package] RESULT: FAILED ($($packages.Count) packages in $Output)"; exit 1 }
$package = $packages[0]
$version = $package.BaseName.Substring('Shumway.'.Length)
"[package] $($package.Name), {0:N0} KB" -f ($package.Length / 1KB)

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
try {
    $held = @($zip.Entries | ForEach-Object { $_.FullName } |
        Where-Object { $_ -notmatch '^(_rels/|package/|\[Content_Types\]\.xml$)' -and $_ -notmatch '\.nuspec$' } |
        Sort-Object)
    $nuspecEntry = $zip.Entries | Where-Object { $_.FullName -match '\.nuspec$' } | Select-Object -First 1
    $reader = New-Object System.IO.StreamReader($nuspecEntry.Open())
    $nuspec = $reader.ReadToEnd()
    $reader.Dispose()
}
finally { $zip.Dispose() }

$differences = @(Compare-Object $expected $held)
if ($differences.Count -eq 0) { "[package] Passed! the package holds its $($expected.Count) files" }
else {
    $failed = $true
    '[package] Failed! the files of the package:'
    $differences | ForEach-Object {
        "[package]   {0} {1}" -f $(if ($_.SideIndicator -eq '<=') { 'missing' } else { 'not expected' }), $_.InputObject
    }
}

# The engine's assemblies are in the package: it asks for no other.
if ($nuspec -match '<dependency ') { $failed = $true; '[package] Failed! the package depends on another package' }
else { '[package] Passed! the package depends on no other' }

$work = Join-Path ([System.IO.Path]::GetTempPath()) "shumway-package-smoke-$PID"
if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory -Force $work | Out-Null
try {
    # The package comes from the directory it was packed into and from nowhere
    # else; the rest (a targeting pack, for one) comes from nuget.org.
    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <config>
    <add key="globalPackagesFolder" value="packages" />
  </config>
  <packageSources>
    <clear />
    <add key="packed" value="$((Resolve-Path $Output).Path)" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="packed">
      <package pattern="Shumway" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -Path (Join-Path $work 'nuget.config') -Encoding UTF8

    foreach ($framework in $Frameworks) {
        "[package] an application for $framework..."
        # A directory to each: a restore for one framework is not one for another.
        $app = Join-Path $work $framework
        New-Item -ItemType Directory -Force $app | Out-Null
        Copy-Item (Join-Path $root 'tests/Shumway.Smoke.Package/*') $app -Recurse -Exclude 'bin', 'obj'
        Push-Location $app
        try {
            & dotnet build -c Release --nologo -v q "-p:ShumwaySmokeFramework=$framework" "-p:ShumwayPackageVersion=$version" |
                ForEach-Object { "[package]   $_" }
            $code = $LASTEXITCODE
            if ($code -eq 0) {
                & dotnet "bin/Release/$framework/shumway-smoke-package.dll" $version | ForEach-Object { "[package]   $_" }
                $code = $LASTEXITCODE
            }
        }
        finally { Pop-Location }
        if ($code -eq 0) { "[package] Passed! the application for $framework" }
        else { $failed = $true; "[package] Failed! the application for $framework (exit code $code)" }
    }
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}

"[package] RESULT: $(if ($failed) { 'FAILED' } else { 'PASSED' })"
if ($failed) { exit 1 }
exit 0
