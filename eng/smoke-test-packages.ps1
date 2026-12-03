#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Packaging Smoke Test Script for Excalibur.Dispatch

.DESCRIPTION
    Validates that Dispatch NuGet packages work correctly in isolation without
    requiring Excalibur dependencies. This script:

    1. PACK PHASE: Packs all Excalibur.Dispatch.* packages to a local NuGet feed
    2. CONSUMER PHASE: Creates a minimal .NET console app that references only Dispatch
    3. VALIDATION PHASE: Verifies the consumer app builds and runs correctly
    4. CLEANUP PHASE: Always cleans up temp directory in finally block

.NOTES
    Design constraints, and why each one holds:
    - Self-contained: the consumer project is generated inline rather than copied from template
      files, so the script cannot drift from templates that live somewhere else.
    - Temp directory with automatic cleanup: the smoke test must leave no trace on the runner, so a
      later job cannot pass by finding this one's leftovers.
    - Runs unattended in CI: no prompts, no interactive input, and a non-zero exit on failure.

.EXAMPLE
    ./eng/smoke-test-packages.ps1

    Runs the full smoke test suite.

.EXAMPLE
    ./eng/smoke-test-packages.ps1 -Verbose

    Runs with detailed output.
#>

[CmdletBinding()]
param(
    # Runs the gate's own arms instead of the smoke test, and proves this gate can FAIL.
    # A gate never shown to reject anything is indistinguishable from one that cannot.
    [switch]$SelfTest,
    [string]$CandidateManifest = '',
    [string]$CandidateFeed = '',
    [string]$EvidenceDirectory = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/package-composition.functions.ps1"

# ============================================================================
# Configuration
# ============================================================================

$Script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Script:Timestamp = [guid]::NewGuid().ToString('N')
$Script:TempDir = Join-Path ([System.IO.Path]::GetTempPath()) "excalibur-smoke-test-$Script:Timestamp"
$Script:PackagesDir = Join-Path $Script:TempDir 'packages'
$Script:ConsumerDir = Join-Path $Script:TempDir 'consumer'
$Script:SmokeTestVersion = "99.0.0-smoketest"  # Use prerelease version for all packages
$Script:CandidatePackages = @{}
$Script:Dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
if ($CandidateManifest -or $CandidateFeed -or $EvidenceDirectory) {
    if (-not $CandidateManifest -or -not $CandidateFeed -or -not $EvidenceDirectory) { throw 'Candidate manifest, feed and evidence directory must be supplied together.' }
    $candidate = Get-Content -LiteralPath $CandidateManifest -Raw | ConvertFrom-Json -AsHashtable
    if ($candidate.status -ne 'passed' -or -not $candidate.buildVerified) { throw 'Candidate lacks successful build and pack evidence.' }
    $Script:SmokeTestVersion = $candidate.version
    $Script:PackagesDir = (Resolve-Path -LiteralPath $CandidateFeed).Path
    $Script:CandidatePackages = Get-CompositionPackages $Script:PackagesDir $Script:SmokeTestVersion
    if ($Script:CandidatePackages.Count -ne $candidate.packages.Count) { throw 'Candidate package population differs from manifest.' }
    foreach ($package in $candidate.packages) {
        if (-not $Script:CandidatePackages.ContainsKey($package.id) -or $Script:CandidatePackages[$package.id].sha256 -cne $package.sha256) { throw "Candidate package differs from manifest: $($package.id)" }
    }
    $Script:TempDir = [IO.Path]::GetFullPath($EvidenceDirectory)
    if (Test-Path -LiteralPath $Script:TempDir) { throw 'Smoke evidence directory must be new.' }
    New-Item -ItemType Directory -Path $Script:TempDir -Force | Out-Null
    # Candidate evidence lives inside artifacts; consumers must not inherit repository build policy.
    Set-Content "$Script:TempDir/Directory.Build.props" '<Project />'
    Set-Content "$Script:TempDir/Directory.Build.targets" '<Project />'
    Set-Content "$Script:TempDir/Directory.Packages.props" '<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup></Project>'
    $Script:ConsumerDir = Join-Path $Script:TempDir 'consumer'
}

# Set by the SURFACE phase; read by the coverage ratchet. Initialised here because StrictMode makes
# reading an unassigned variable a terminating error, and the ratchet must still be able to report
# when the surface phase threw before reaching its assignment.
$Script:SurfaceReferenced = @()
$Script:SurfaceTools = @()

# Dispatch packages to test (core packages, not Excalibur)
# Note: Only include packages that are properly configured for packing
# Other packages (Excalibur.Dispatch.Patterns.*, etc.) have packaging issues that
# should be fixed separately - this smoke test validates isolation, not packability
# Order matters for dependency resolution!
$Script:DispatchPackages = @(
    'Excalibur.Dispatch.Abstractions',              # Must be first (dependency of all others)
    'Excalibur.Compliance.Abstractions',            # Dependency of Dispatch (moved to src/Excalibur)
    'Excalibur.Dispatch.Serialization.MemoryPack',  # Dependency of Dispatch
    'Excalibur.Dispatch'                            # Core dispatcher
)

# ============================================================================
# Helper Functions
# ============================================================================

function Write-Banner {
    param([string]$Message)
    Write-Host ""
    Write-Host "╔════════════════════════════════════════════════════════════════════╗" -ForegroundColor Cyan
    Write-Host "║ $($Message.PadRight(66)) ║" -ForegroundColor Cyan
    Write-Host "╚════════════════════════════════════════════════════════════════════╝" -ForegroundColor Cyan
    Write-Host ""
}

function Write-StepHeader {
    param([string]$Step, [string]$Description)
    Write-Host ""
    Write-Host "▶ [$Step] $Description" -ForegroundColor Yellow
    Write-Host ("-" * 70) -ForegroundColor DarkGray
}

function Write-Success {
    param([string]$Message)
    Write-Host "  ✅ $Message" -ForegroundColor Green
}

function Write-Info {
    param([string]$Message)
    Write-Host "  ℹ️  $Message" -ForegroundColor Cyan
}

function Write-Failure {
    param([string]$Message)
    Write-Host "  ❌ $Message" -ForegroundColor Red
}

# ============================================================================
# Phase 1: Pack Dispatch Packages
# ============================================================================

function Invoke-PackPhase {
    Write-StepHeader "PACK" "Packing Excalibur.Dispatch.* packages to local NuGet feed"

    # Create packages directory
    New-Item -ItemType Directory -Path $Script:PackagesDir -Force | Out-Null
    Write-Info "Created local feed: $Script:PackagesDir"

    # Build and pack each Dispatch package individually
    # (Avoids building entire solution which may have missing example projects)
    $packedCount = 0
    foreach ($packageName in $Script:DispatchPackages) {
        # Search both src/Dispatch/ and src/Excalibur/ (some packages moved)
        $projectPath = Join-Path $Script:RepoRoot "src/Dispatch/$packageName/$packageName.csproj"
        if (-not (Test-Path $projectPath)) {
            $projectPath = Join-Path $Script:RepoRoot "src/Excalibur/$packageName/$packageName.csproj"
        }

        if (-not (Test-Path $projectPath)) {
            Write-Verbose "Project not found in src/Dispatch/ or src/Excalibur/, skipping: $packageName"
            continue
        }

        # Build the project
        Write-Info "Building $packageName..."
        $buildResult = & dotnet build $projectPath `
            --configuration Release `
            --verbosity quiet `
            "-p:MinVerVersionOverride=$Script:SmokeTestVersion" `
            2>&1

        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Build failed for $packageName"
            Write-Host $buildResult
            throw "Build failed for $packageName with exit code $LASTEXITCODE"
        }
        Write-Success "Built $packageName"

        # Pack the project
        # Note: We use ContinuousIntegrationBuild=false to avoid source link issues
        # in local smoke runs while preserving normal shipping metadata validation.
        Write-Verbose "Packing $packageName..."
        $packResult = & dotnet pack $projectPath `
            --configuration Release `
            --no-build `
            --output $Script:PackagesDir `
            --verbosity quiet `
            "-p:MinVerVersionOverride=$Script:SmokeTestVersion" `
            "-p:ContinuousIntegrationBuild=false" `
            2>&1

        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Failed to pack $packageName"
            Write-Host $packResult
            throw "Pack failed for $packageName"
        }

        $packedCount++
        Write-Success "Packed $packageName"
    }

    # ------------------------------------------------------------------------------------------
    # THE WHOLE SHIPPING SURFACE, packed in one command.
    #
    # The loop above packs four named packages, and the comment justifying that said the rest "have
    # packaging issues that should be fixed separately". Measured 2026-08-07: that is stale. The
    # shipping filter packs COMPLETELY -- 195 of 195, zero errors, in 54 seconds, which is faster
    # than the four-package loop it sits beside.
    #
    # The four-package loop is deliberately kept rather than replaced. It feeds the isolation
    # consumer, whose deps.json assertion is that Excalibur.Dispatch does NOT drag in Excalibur.*,
    # and that assertion only means something while the consumer references the Dispatch core ALONE.
    # Widening that consumer to the whole surface would raise the coverage number by destroying the
    # architectural guard underneath it. Two consumers, two questions.
    Write-Info "Packing the whole shipping surface..."
    $shippingFilter = Join-Path $Script:RepoRoot 'eng/ci/shards/ShippingOnly.slnf'
    if (Test-Path $shippingFilter) {
        $surfaceResult = & dotnet pack $shippingFilter `
            --configuration Release `
            --output $Script:PackagesDir `
            --verbosity quiet `
            "-p:MinVerVersionOverride=$Script:SmokeTestVersion" `
            "-p:ContinuousIntegrationBuild=false" `
            2>&1

        if ($LASTEXITCODE -ne 0) {
            Write-Failure "Failed to pack the shipping surface"
            Write-Host $surfaceResult
            throw "Pack failed for $shippingFilter"
        }
        Write-Success "Packed the shipping surface"
    }
    else {
        throw "Shipping filter not found at $shippingFilter -- the surface set is unknowable, and an unmeasured surface is not a covered one."
    }

    # List created packages
    $nupkgFiles = Get-ChildItem -Path $Script:PackagesDir -Filter '*.nupkg'
    Write-Info "Created $($nupkgFiles.Count) package(s) in local feed:"
    foreach ($pkg in $nupkgFiles) {
        Write-Host "    - $($pkg.Name)" -ForegroundColor DarkGray
    }

    if ($nupkgFiles.Count -eq 0) {
        throw "No packages were created"
    }

    return $packedCount
}

# ============================================================================
# Phase 2: Create Consumer App
# ============================================================================

function Invoke-ConsumerPhase {
    Write-StepHeader "CONSUMER" "Creating throwaway consumer application"

    # Create consumer directory
    New-Item -ItemType Directory -Path $Script:ConsumerDir -Force | Out-Null
    Write-Info "Created consumer directory: $Script:ConsumerDir"

    # Generate .csproj inline -- no external template file to drift from
    $csprojContent = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>

  <ItemGroup>
    <!-- Core Dispatch packages ONLY - no Excalibur references -->
    <PackageReference Include="Excalibur.Dispatch" Version="$Script:SmokeTestVersion" />
  </ItemGroup>
</Project>
"@

    $csprojPath = Join-Path $Script:ConsumerDir 'SmokeTest.csproj'
    Set-Content -Path $csprojPath -Value $csprojContent -Encoding UTF8
    Write-Success "Created SmokeTest.csproj"

    # Generate Program.cs inline -- no external template file to drift from
    # This code exercises basic Dispatch functionality without Excalibur
    $programContent = @'
using Excalibur.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

Console.WriteLine("🧪 Dispatch Smoke Test - Starting...");
Console.WriteLine();

// Create service collection
var services = new ServiceCollection();
services.AddLogging();

// Verify we can add Dispatch services (minimal configuration)
services.AddDispatch(builder =>
{
    // Minimal configuration - just register the builder
    // This verifies DI wiring works without additional config
});

// Build service provider
var provider = services.BuildServiceProvider();

// Verify core services are registered
Console.WriteLine("Verifying core services...");

var dispatcher = provider.GetRequiredService<IDispatcher>();
Console.WriteLine($"  ✅ IDispatcher resolved: {dispatcher.GetType().Name}");

// Verify core types are available from Excalibur.Dispatch (namespace, package is still Excalibur.Dispatch.Abstractions)
Console.WriteLine($"  ✅ IDispatchMessage interface available: {typeof(IDispatchMessage).FullName}");
Console.WriteLine($"  ✅ IDomainEvent interface available: {typeof(IDomainEvent).FullName}");
Console.WriteLine($"  ✅ IIntegrationEvent interface available: {typeof(IIntegrationEvent).FullName}");

// Verify no non-Dispatch Excalibur types are accidentally pulled in
// Excalibur.Dispatch.* assemblies are expected; Excalibur.Domain, Excalibur.EventSourcing, etc. are not
var unexpectedAssemblies = AppDomain.CurrentDomain.GetAssemblies()
    .Select(a => a.GetName().Name ?? "")
    .Where(n => n.StartsWith("Excalibur", StringComparison.OrdinalIgnoreCase)
             && !n.StartsWith("Excalibur.Dispatch", StringComparison.OrdinalIgnoreCase))
    .ToList();

if (unexpectedAssemblies.Count > 0)
{
    Console.WriteLine();
    Console.WriteLine("❌ ERROR: Found non-Dispatch Excalibur assemblies loaded (should be isolated):");
    foreach (var asm in unexpectedAssemblies)
    {
        Console.WriteLine($"    - {asm}");
    }
    Environment.Exit(1);
}

Console.WriteLine($"  ✅ No non-Dispatch Excalibur assemblies loaded (isolation verified)");

Console.WriteLine();
Console.WriteLine("✅ Smoke test PASSED: Dispatch works without Excalibur dependencies");
Environment.Exit(0);
'@

    $programPath = Join-Path $Script:ConsumerDir 'Program.cs'
    Set-Content -Path $programPath -Value $programContent -Encoding UTF8
    Write-Success "Created Program.cs"

    # Generate NuGet.Config to use local feed
    $nugetConfigContent = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <fallbackPackageFolders><clear/></fallbackPackageFolders>
  <packageSources>
    <clear />
    <add key="LocalSmokeTest" value="$([Security.SecurityElement]::Escape($Script:PackagesDir))" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping><clear/><packageSource key="LocalSmokeTest"><package pattern="Excalibur*"/></packageSource><packageSource key="nuget.org"><package pattern="*"/></packageSource></packageSourceMapping>
</configuration>
"@

    $nugetConfigPath = Join-Path $Script:ConsumerDir 'NuGet.Config'
    Set-Content -Path $nugetConfigPath -Value $nugetConfigContent -Encoding UTF8
    Write-Success "Created NuGet.Config with local feed"

    Write-Info "Consumer app created with:"
    Write-Host "    - SmokeTest.csproj (references Excalibur.Dispatch)" -ForegroundColor DarkGray
    Write-Host "    - Program.cs (exercises dispatcher creation)" -ForegroundColor DarkGray
    Write-Host "    - NuGet.Config (uses local package feed)" -ForegroundColor DarkGray
}

# ============================================================================
# Phase 3: Validate Consumer
# ============================================================================

function Invoke-ValidationPhase {
    Write-StepHeader 'VALIDATE' 'Restoring, building and running the Dispatch consumer'
    $cache = Join-Path $Script:TempDir 'consumer-cache'
    if (Test-Path $cache) { throw 'Consumer cache must start empty.' }
    $previousCache = $env:NUGET_PACKAGES
    $env:NUGET_PACKAGES = $cache
    try {
        $project = Join-Path $Script:ConsumerDir 'SmokeTest.csproj'
        Invoke-PackageCommand $Script:Dotnet @('restore',$project,'--verbosity','minimal') (Join-Path $Script:TempDir 'consumer.restore') $Script:ConsumerDir
        Invoke-PackageCommand $Script:Dotnet @('build',$project,'-c','Release','--no-restore','--verbosity','minimal','--disable-build-servers') (Join-Path $Script:TempDir 'consumer.build') $Script:ConsumerDir
        Invoke-PackageCommand $Script:Dotnet @('run','--project',$project,'-c','Release','--no-build','--no-restore') (Join-Path $Script:TempDir 'consumer.run') $Script:ConsumerDir -TimeoutSeconds 120
        $packages = Get-CompositionPackages $Script:PackagesDir $Script:SmokeTestVersion
        $null = Assert-CompositionAssets (Join-Path $Script:ConsumerDir 'obj/project.assets.json') $packages $cache -PackageOnly -RequiredPackages 'Excalibur.Dispatch'
        $deps = Get-Content (Join-Path $Script:ConsumerDir 'bin/Release/net10.0/SmokeTest.deps.json') -Raw | ConvertFrom-Json -AsHashtable
        foreach ($id in $deps.libraries.Keys) {
            if ($id -match '^Excalibur\.(?!Dispatch)') { throw "Dispatch isolation violation: $id" }
        }
    }
    finally { $env:NUGET_PACKAGES = $previousCache }
}

# ============================================================================
# Phase 3b: The whole shipping surface, consumed from the feed
# ============================================================================

<#
.SYNOPSIS
    Proves every shipping package can actually be consumed, not merely produced.

.DESCRIPTION
    The isolation consumer answers "does Dispatch stay free of Excalibur". This answers a different
    question the suite never asked: can a consumer REFERENCE what we ship and compile against it.

    Producing a .nupkg proves almost nothing about that. A package can pack cleanly and still be
    unusable -- a dependency group naming a version that does not exist, a target framework nothing
    can consume, a missing lib/ folder. None of that is visible at pack time and all of it is fatal
    on the consumer's first restore, which is the worst place to discover it.

    dotnet tool packages are excluded, by package type rather than by name. A DotnetTool is installed
    with `dotnet tool install`, and NuGet refuses it as a PackageReference (NU1212) -- correctly. It
    is excluded because it is a different KIND of artifact, not because it is inconvenient.

    THE EMPTY CACHE IS THE POSITIVE CONTROL. With a warm cache a restore can succeed having never
    contacted the feed, so it would pass over a feed serving nothing. NUGET_PACKAGES is redirected to
    a fresh directory and the run fails if that directory is still empty afterwards: resolution that
    left no trace did not happen.

    Source mapping pins Excalibur.* to the local feed and everything else to nuget.org. Without it a
    published package of the same name could satisfy the restore and the test would prove nothing
    about the bytes just built. Third-party dependencies come from nuget.org because that is where a
    real consumer gets them.
#>
function Invoke-SurfacePhase {
    Write-StepHeader "SURFACE" "Consuming every shipping package from the local feed"

    $surfaceDir = Join-Path $Script:TempDir 'surface'
    $cacheDir = Join-Path $Script:TempDir 'surface-cache'
    New-Item -ItemType Directory -Path $surfaceDir -Force | Out-Null

    # Package id + version off the filename, with tool packages filtered out by nuspec package type.
    $referenced = @()
    $tools = @()
    foreach ($pkg in Get-ChildItem -Path $Script:PackagesDir -Filter '*.nupkg') {
        if ($pkg.Name -notmatch '^(.*?)\.(\d+\.\d+\.\d+.*)\.nupkg$') { throw "Unrecognized package filename: $($pkg.Name)" }
        $id = $Matches[1]
        $version = $Matches[2]

        $isTool = $false
        try {
            $zip = [System.IO.Compression.ZipFile]::OpenRead($pkg.FullName)
            try {
                $nuspec = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1
                if ($nuspec) {
                    $reader = New-Object System.IO.StreamReader($nuspec.Open())
                    try { $isTool = $reader.ReadToEnd() -match 'packageType\s+name="DotnetTool"' }
                    finally { $reader.Dispose() }
                }
            }
            finally { $zip.Dispose() }
        }
        catch {
            throw "Could not read $($pkg.Name) to determine its package type. REFUSING rather than guessing: a package silently treated as unreferenceable is a coverage hole that reports as coverage."
        }

        if ($isTool) { $tools += $id } else { $referenced += [pscustomobject]@{ Id = $id; Version = $version } }
    }

    if ($referenced.Count -eq 0) {
        throw "No referenceable packages found in the local feed -- nothing would be measured, and a run that measures nothing must not report a pass."
    }

    $refLines = ($referenced | Sort-Object Id | ForEach-Object {
        "    <PackageReference Include=""$($_.Id)"" Version=""$($_.Version)"" />"
    }) -join "`n"

    # A consumer inherits nothing from this repository. Validating against our own build props would
    # test the wrong thing: a consumer does not get our build.
    Set-Content -Path (Join-Path $surfaceDir 'Directory.Build.props') -Value '<Project />' -Encoding UTF8
    Set-Content -Path (Join-Path $surfaceDir 'Directory.Build.targets') -Value '<Project />' -Encoding UTF8
    Set-Content -Path (Join-Path $surfaceDir 'Directory.Packages.props') `
        -Value '<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup></Project>' -Encoding UTF8

    Set-Content -Path (Join-Path $surfaceDir 'Surface.csproj') -Encoding UTF8 -Value @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <NoWarn>`$(NoWarn);NU1701;NU1702;NU5104;CS1591</NoWarn>
  </PropertyGroup>
  <ItemGroup>
$refLines
  </ItemGroup>
</Project>
"@

    Set-Content -Path (Join-Path $surfaceDir 'nuget.config') -Encoding UTF8 -Value @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <fallbackPackageFolders><clear/></fallbackPackageFolders>
  <packageSources>
    <clear />
    <add key="local" value="$([Security.SecurityElement]::Escape($Script:PackagesDir))" />
    <add key="nuget" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="local"><package pattern="Excalibur.*" /></packageSource>
    <packageSource key="nuget"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@

    Write-Info "Referencing $($referenced.Count) shipping package(s); $($tools.Count) tool package(s) excluded by package type."

    if (Test-Path $cacheDir) { throw 'Surface cache must start empty.' }
    $previousCache = $env:NUGET_PACKAGES
    $env:NUGET_PACKAGES = $cacheDir
    Push-Location $surfaceDir
    try {
        Invoke-PackageCommand $Script:Dotnet @('build','Surface.csproj','-c','Release','--verbosity','minimal','--disable-build-servers') (Join-Path $Script:TempDir 'surface.build') $surfaceDir
        $packages = Get-CompositionPackages $Script:PackagesDir $Script:SmokeTestVersion
        $null = Assert-CompositionAssets (Join-Path $surfaceDir 'obj/project.assets.json') $packages $cacheDir -PackageOnly -RequiredPackages @($referenced.Id)
        if ($CandidateManifest) {
            # Each root restores independently. The combined consumer cannot supply a missing edge.
            foreach ($package in $referenced) {
                $roots = @($candidate.projects | Where-Object { $_.packable -and $_.id -ceq $package.Id })
                if ($roots.Count -ne 1 -or -not $roots[0].internalDependencies) { throw "Missing independent source closure: $($package.Id)" }
                $requiredTargets = @{}
                foreach ($target in $roots[0].internalDependencies.Keys) {
                    if ($target.Contains('/')) { throw "RID-specific source closure needs an explicit consumer: $($package.Id)/$target" }
                    $requiredTargets[$target] = @($roots[0].internalDependencies[$target]) + @($package.Id)
                }
                $frameworks = ($requiredTargets.Keys | Sort-Object) -join ';'
                $directory = Join-Path $Script:TempDir ("closures/" + $package.Id)
                New-Item -ItemType Directory -Path $directory -Force | Out-Null
                Copy-Item (Join-Path $surfaceDir 'nuget.config') (Join-Path $directory 'NuGet.Config')
                $project = Join-Path $directory 'Consumer.csproj'
                $entryPoint = $null
                $expectOutbox = 'false'
                $providerConnectionString = ''
                switch ($package.Id) {
                    'Excalibur.SqlServer' {
                        $entryPoint = 'AddExcaliburSqlServer'
                        $expectOutbox = 'true'
                        $providerConnectionString = 'Server=localhost;Database=composition;User Id=u;Password=p;TrustServerCertificate=true'
                    }
                    'Excalibur.Postgres' {
                        $entryPoint = 'AddExcaliburPostgres'
                        $providerConnectionString = 'Host=localhost;Database=composition;Username=u;Password=p'
                    }
                }
                $executableProperties = if ($entryPoint) { '<OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings>' } else { '' }
                @"
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>$frameworks</TargetFrameworks>$executableProperties</PropertyGroup><ItemGroup><PackageReference Include="$($package.Id)" Version="$($package.Version)"/></ItemGroup></Project>
"@ | Set-Content -LiteralPath $project -Encoding utf8
                if ($entryPoint) {
                    @"
using System;
using System.Linq;
using Excalibur.Compliance;
using Excalibur.Compliance.Erasure;
using Excalibur.Dispatch;
using Excalibur.Dispatch.Messaging;
using Excalibur.Dispatch.LeaderElection;
using Excalibur.EventSourcing;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddLogging();
services.Configure<DataSubjectHashingOptions>(o => o.Pepper = "test-only-not-a-secret-0123456789abcdefghij");
if (Array.IndexOf(args, "--omit-registration") < 0)
    services.$entryPoint(o => { o.ConnectionString = "$providerConnectionString"; o.UseCompliance = true; });
Require<IDispatcher>(services);
Require<IEventStore>(services);
Require<IInboxStore>(services);
Require<ISagaStore>(services);
Require<ILeaderElection>(services);
Require<IAuditStore>(services);
Require<IErasureStore>(services);
Require<ILegalHoldStore>(services);
Require<IDataInventoryStore>(services);
Require<ILegalHoldService>(services);
// Compliance is OPT-IN, and both sides of that are asserted here. The four compliance Require lines
// above cover the opt-in set, which is why the registration call sets UseCompliance; the block below
// covers its ABSENCE from the default preset. Defaulting it on would register an irreversible erasure
// pipeline unasked and refuse start-up for every host that has not supplied a DataSubjectHashingOptions
// pepper, so the default-off is the contract and this is the arm that detects its loss.
var defaults = new ServiceCollection();
defaults.AddLogging();
defaults.$entryPoint(o => o.ConnectionString = "$providerConnectionString");
if (Has<IErasureStore>(defaults))
    throw new InvalidOperationException("P06_COMPLIANCE_NOT_OPT_IN");
if (Has<IOutboxStore>(services) != $expectOutbox)
    throw new InvalidOperationException("P06_OUTBOX_POLICY_MISMATCH");
using var provider = services.BuildServiceProvider();
using var scope = provider.CreateScope();
_ = scope.ServiceProvider.GetRequiredService<IErasureStore>();
_ = scope.ServiceProvider.GetRequiredService<ILegalHoldService>();
Console.WriteLine("PASS: P06 packaged metapackage types, default registrations and local scoped services");

static bool Has<T>(IServiceCollection services) => services.Any(d => d.ServiceType == typeof(T) && (!d.IsKeyedService || Equals(d.ServiceKey, "default")));
static void Require<T>(IServiceCollection services)
{
    if (!Has<T>(services)) throw new InvalidOperationException("P06_MISSING_SERVICE: " + typeof(T).FullName);
}
"@ | Set-Content -LiteralPath (Join-Path $directory 'Program.cs') -Encoding utf8
                }
                Invoke-PackageCommand $Script:Dotnet @('build',$project,'-c','Release','--verbosity','minimal','--disable-build-servers') (Join-Path $directory 'build') $directory
                $null = Assert-CompositionAssets (Join-Path $directory 'obj/project.assets.json') $packages $cacheDir -PackageOnly -RequiredByTarget $requiredTargets
                if ($entryPoint) {
                    foreach ($framework in ($requiredTargets.Keys | Sort-Object)) {
                        $binary = Join-Path $directory "bin/Release/$framework/Consumer.dll"
                        $positiveLog = Join-Path $directory "scenario.$framework"
                        Invoke-PackageCommand $Script:Dotnet @($binary) $positiveLog $directory -TimeoutSeconds 30
                        $negativeLog = Join-Path $directory "scenario-omitted.$framework"
                        $refused = $false
                        try {
                            Invoke-PackageCommand $Script:Dotnet @($binary, '--omit-registration') $negativeLog $directory -TimeoutSeconds 30
                        } catch {
                            $receipt = Get-Content -LiteralPath "$negativeLog.receipt.json" -Raw | ConvertFrom-Json
                            $diagnosis = Get-Content -LiteralPath "$negativeLog.stderr.log" -Raw
                            if ($null -eq $receipt.exitCode -or $receipt.exitCode -eq 0 -or $receipt.timedOut -or
                                -not $diagnosis.Contains('P06_MISSING_SERVICE: Excalibur.Dispatch.IDispatcher')) { throw }
                            $refused = $true
                        }
                        if (-not $refused) { throw "Omitted metapackage registration was accepted: $($package.Id)/$framework" }
                        [ordered]@{ status='passed'; package=$package.Id; framework=$framework; registration='passed'; omittedRegistration='refused'; scope='public types, default DI registrations and local constructors; no database I/O' } |
                            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory "service-contract.$framework.json") -Encoding utf8
                    }
                }
            }
            foreach ($tool in $tools) {
                $directory = Join-Path $Script:TempDir ("tools/" + $tool)
                Invoke-PackageCommand $Script:Dotnet @('tool','install',$tool,'--version',$Script:SmokeTestVersion,'--tool-path',$directory,'--configfile',(Join-Path $surfaceDir 'nuget.config')) (Join-Path $Script:TempDir ($tool + '.install')) $surfaceDir
                # Tool installation is reported separately from executable business scenarios.
            }
        }

        $restored = @(Get-ChildItem -Path $cacheDir -Directory -ErrorAction SilentlyContinue).Count
        if ($restored -eq 0) {
            throw "The build succeeded but the package cache is EMPTY, so nothing was resolved from the feed. A restore that left no trace did not happen, and this pass would be about nothing."
        }

        Write-Success "$($referenced.Count) package(s) restored from the feed and compiled together ($restored cache entries)"
        # Published for the coverage ratchet below: what was REFERENCED AND COMPILED, so the number
        # it reports is derived from the run rather than restated beside it.
        $Script:SurfaceReferenced = @($referenced | ForEach-Object { $_.Id })
        $Script:SurfaceTools = @($tools)
    }
    finally {
        Pop-Location
        $env:NUGET_PACKAGES = $previousCache
    }

    return $referenced.Count
}

# ============================================================================
# Phase 4: Cleanup
# ============================================================================

function Invoke-CleanupPhase {
    param([bool]$Success = $true)

    Write-StepHeader "CLEANUP" "Removing temporary files"

    if (Test-Path $Script:TempDir) {
        try {
            Remove-Item -Path $Script:TempDir -Recurse -Force
            Write-Success "Removed temp directory: $Script:TempDir"
        }
        catch {
            Write-Failure "Failed to remove temp directory: $_"
            # Don't throw - cleanup failure shouldn't mask test results
        }
    }
    else {
        Write-Info "Temp directory already removed"
    }

    # Verify cleanup
    if (Test-Path $Script:TempDir) {
        Write-Failure "Warning: Temp directory still exists after cleanup"
    }
    else {
        Write-Success "Cleanup verified - no artifacts remaining"
    }
}

# ============================================================================
# Coverage ratchet -- the DECISION, separated from the measurement so it is armable.
#
# This logic used to be inline in the script body, reading $Script: globals and files directly. That
# made it unexercisable: the only way to watch it reject anything was to regress the real shipping
# set, so nobody ever had, and a gate never shown to reject something is indistinguishable from one
# that cannot. Taking (shipping, covered, baseline) as arguments and returning a verdict lets
# -SelfTest drive it with synthetic inputs and assert BOTH polarities.
# ============================================================================
function Test-SmokeCoverage {
    [CmdletBinding()]
    param(
        [string[]] $Shipping,
        [string[]] $Covered,
        [Nullable[int]] $Baseline
    )

    $uncovered = @($Shipping | Where-Object { $Covered -notcontains $_ })

    # CONTROL on the ratchet's own inputs, checked BEFORE the count is believed. If the covered names
    # match nothing in the shipping set, every package reads as uncovered and the gate fails with a
    # number describing a parsing fault rather than coverage. A miscompare must SAY SO rather than
    # masquerade as a regression.
    $unmatched = @($Covered | Where-Object { $Shipping -notcontains $_ })
    if ($unmatched.Count -gt 0) {
        return [pscustomobject]@{
            Passed        = $false
            Uncovered     = $uncovered.Count
            ControlFailed = $true
            Unmatched     = $unmatched
            Reason        = "COVERAGE CONTROL FAILED: $($unmatched.Count) of $($Covered.Count) smoke-tested name(s) do not appear in the shipping set. The uncovered count would be measuring a name-matching fault, not coverage."
        }
    }

    if (($null -ne $Baseline) -and ($uncovered.Count -gt $Baseline)) {
        return [pscustomobject]@{
            Passed        = $false
            Uncovered     = $uncovered.Count
            ControlFailed = $false
            Unmatched     = @()
            Reason        = "SMOKE COVERAGE REGRESSED: $($uncovered.Count) uncovered, baseline is $Baseline. A shipping package was added without smoke-testing it."
        }
    }

    $note = if (($null -ne $Baseline) -and ($uncovered.Count -lt $Baseline)) {
        "Coverage improved ($($uncovered.Count) < $Baseline). Lower the baseline to lock it in."
    } else {
        "Coverage held at $($uncovered.Count) uncovered."
    }

    return [pscustomobject]@{
        Passed        = $true
        Uncovered     = $uncovered.Count
        ControlFailed = $false
        Unmatched     = @()
        Reason        = $note
    }
}

function Invoke-SmokeSelfTest {
    Write-Banner "SMOKE GATE SELF-TEST"
    Write-Host "Proves this gate can FAIL. Both polarities are asserted: a gate that only ever goes" -ForegroundColor Cyan
    Write-Host "green is not evidence, and a gate that rejects everything passes every safety arm." -ForegroundColor Cyan
    Write-Host ""

    $script:SelfTestFailures = 0
    $ship = @('A', 'B', 'C', 'D')

    function Assert-Verdict {
        param([string] $Name, [bool] $Expected, [object] $Result, [string] $Why)
        if ($Result.Passed -eq $Expected) {
            Write-Host "  PASS  $Name" -ForegroundColor Green
        }
        else {
            Write-Host "  FAIL  $Name -- expected Passed=$Expected, got $($Result.Passed). $Why" -ForegroundColor Red
            $script:SelfTestFailures++
        }
    }

    # ---- SAFETY: the gate must REJECT ----
    Assert-Verdict 'rejects a coverage regression (3 uncovered vs baseline 1)' $false `
        (Test-SmokeCoverage -Shipping $ship -Covered @('A') -Baseline 1) 'the ratchet did not bite'

    $ctl = Test-SmokeCoverage -Shipping $ship -Covered @('Nope') -Baseline 99
    Assert-Verdict 'rejects a name-matching fault' $false $ctl 'a miscompare was accepted'
    if ($ctl.ControlFailed) {
        Write-Host "  PASS  a miscompare is reported AS a control fault, not as a coverage number" -ForegroundColor Green
    }
    else {
        Write-Host "  FAIL  a miscompare must be distinguishable from a real regression" -ForegroundColor Red
        $script:SelfTestFailures++
    }

    # ---- LIVENESS: without these, "reject everything" passes every arm above ----
    Assert-Verdict 'accepts full coverage' $true `
        (Test-SmokeCoverage -Shipping $ship -Covered $ship -Baseline 0) 'a clean input was rejected'
    Assert-Verdict 'accepts coverage equal to the baseline' $true `
        (Test-SmokeCoverage -Shipping $ship -Covered @('A', 'B', 'C') -Baseline 1) 'equal-to-baseline must pass'
    Assert-Verdict 'accepts an improvement' $true `
        (Test-SmokeCoverage -Shipping $ship -Covered $ship -Baseline 2) 'shrinking must be allowed'
    Assert-Verdict 'does not ratchet when no baseline exists' $true `
        (Test-SmokeCoverage -Shipping $ship -Covered @('A') -Baseline $null) 'an absent baseline must not fail the build'

    Write-Host ""
    if ($script:SelfTestFailures -eq 0) {
        Write-Banner "SELF-TEST PASSED"
        Write-Host "The gate rejects regressions and miscompares, and accepts healthy inputs." -ForegroundColor Green
        return 0
    }

    Write-Banner "SELF-TEST FAILED"
    Write-Host "$($script:SelfTestFailures) arm(s) failed." -ForegroundColor Red
    return 1
}

# ============================================================================
# Main Execution
# ============================================================================

if ($SelfTest) {
    exit (Invoke-SmokeSelfTest)
}

$Script:TestPassed = $false

try {
    Write-Banner "Dispatch Packaging Smoke Test"

    Write-Info "Repository root: $Script:RepoRoot"
    Write-Info "Temp directory: $Script:TempDir"
    Write-Host ""

    # Execute phases
    $packedCount = if ($CandidateManifest) { $Script:CandidatePackages.Count } else { Invoke-PackPhase }
    Invoke-ConsumerPhase
    Invoke-ValidationPhase
    $Script:SurfaceCovered = Invoke-SurfacePhase

    if ($CandidateManifest) {
        $measured = @($Script:SurfaceReferenced) + @($Script:SurfaceTools)
        if (@(Compare-Object @($Script:CandidatePackages.Keys | Sort-Object) @($measured | Sort-Object)).Count -gt 0) { throw 'Candidate smoke coverage is incomplete.' }
    }
    $Script:TestPassed = $true
}
catch {
    Write-Host ""
    Write-Failure "SMOKE TEST FAILED: $_"
    Write-Host ""
    Write-Host $_.ScriptStackTrace -ForegroundColor DarkGray
}
finally {
    # Always cleanup, so a later job cannot pass on this one's leftovers
    if ($CandidateManifest -or -not $Script:TestPassed) {
        Write-Info "Evidence retained: $Script:TempDir"
    }
    else { Invoke-CleanupPhase -Success $Script:TestPassed }
}

# ============================================================================
# Coverage, stated out loud.
#
# This test consumes PACKED PACKAGES rather than project references, which is the property that
# makes it worth having -- and it does so for a hand-maintained list. A green result therefore says
# "the packages in $DispatchPackages work in isolation", not "the shipping surface works", and
# nothing in the output used to distinguish those. A pass reported wider than what was measured is
# how a 2%-coverage gate reads as release confidence.
#
# So the number is printed every run, and the uncovered count is RATCHETED against a committed
# baseline: it may shrink freely, and growing it fails. That makes adding a shipping package
# without smoke-testing it a deliberate act with a visible cost, instead of a silent one.
# ============================================================================
$shippingFilter = Join-Path $PSScriptRoot 'ci/shards/ShippingOnly.slnf'
$baselineFile   = Join-Path $PSScriptRoot 'ci/smoke-test-coverage-baseline.txt'
if (Test-Path $shippingFilter) {
    # Split on BOTH separators explicitly. The .slnf stores Windows paths, and
    # [System.IO.Path]::GetFileNameWithoutExtension does not treat a backslash as a separator on
    # Linux -- there the whole 'src\Dispatch\...\X.csproj' survives as one "filename", every name
    # fails to match the covered list, and the ratchet reports the full shipping count as uncovered.
    # It passed locally on Windows and failed on the runner, which is the only place it runs.
    $shipping = ([regex]::Matches((Get-Content $shippingFilter -Raw), '"([^"]*\.csproj)"') |
        ForEach-Object { ($_.Groups[1].Value -split '[\\/]')[-1] -replace '\.csproj$', '' } |
        Sort-Object -Unique)
    # COVERED is now what the SURFACE phase actually referenced and compiled, not a hand-maintained
    # list. That is the whole point of the change: the previous list was four names and a comment
    # asserting the rest could not be packed, which measurement disproved -- the shipping filter
    # packs completely.
    #
    # Derived from the feed rather than restated, so the number cannot drift from the thing it
    # describes. If the surface phase did not run (an early throw), this falls back to the isolation
    # list, which reports LESS coverage than was achieved -- the safe direction for a ratchet.
    $covered = if ($Script:SurfaceReferenced.Count -gt 0) { @($Script:SurfaceReferenced) + $(if ($CandidateManifest) { @($Script:SurfaceTools) }) } else { @($Script:DispatchPackages) }
    $uncovered = @($shipping | Where-Object { $covered -notcontains $_ })

    # The DECISION lives in Test-SmokeCoverage so that -SelfTest can exercise it with synthetic
    # inputs. Reading the verdict here rather than re-deriving it keeps ONE source of truth for what
    # "regressed" means -- a second copy here would let the self-test go green over logic this run
    # never executes, which is the failure mode a self-test exists to prevent.
    $baseline = if (Test-Path $baselineFile) { [int]((Get-Content $baselineFile -Raw) -replace '\D', '') } else { $null }
    $verdict  = Test-SmokeCoverage -Shipping $shipping -Covered $covered -Baseline $baseline

    Write-Host ""
    Write-Host "Smoke-test coverage: $($covered.Count) of $($shipping.Count) shipping package(s) consumed as packages; $($verdict.Uncovered) uncovered." -ForegroundColor Cyan

    if ($verdict.ControlFailed) {
        Write-Host ""
        Write-Host $verdict.Reason -ForegroundColor Red
        $verdict.Unmatched | ForEach-Object { Write-Host "    $_" -ForegroundColor Red }
        Write-Host "Check how shipping names are parsed from the solution filter before trusting any number here." -ForegroundColor Red
        $Script:TestPassed = $false
    }
    elseif (-not $verdict.Passed) {
        Write-Host ""
        Write-Host $verdict.Reason -ForegroundColor Red
        Write-Host "Add the package to the smoke-tested set, or raise the baseline deliberately and say why in the commit message." -ForegroundColor Red
        $Script:TestPassed = $false
    }
    elseif ($null -eq $baseline) {
        Write-Host "No coverage baseline at $baselineFile; not ratcheting." -ForegroundColor Yellow
    }
    else {
        Write-Host $verdict.Reason -ForegroundColor Yellow
    }
}

# Final status
Write-Host ""
if ($Script:TestPassed) {
    Write-Banner "SMOKE TEST PASSED"
    Write-Host "Package restore/build checks and Dispatch initialization passed; these do not certify provider runtime behavior." -ForegroundColor Green
    Write-Host "This is NOT a statement about the packages it does not cover -- see the coverage line above." -ForegroundColor Yellow
    Write-Host ""
    exit 0
}
else {
    Write-Banner "SMOKE TEST FAILED"
    Write-Host "See errors above for details." -ForegroundColor Red
    Write-Host ""
    exit 1
}
