[CmdletBinding()]
param([string]$RepositoryRoot = (Split-Path (Split-Path $PSScriptRoot)))
$ErrorActionPreference = 'Stop'
# The real CI pin must stay exact. Synthetic cases below also test the bootstrapper
# against repositories with other host resolution policies.
$pin = Get-Content -Raw -LiteralPath (Join-Path $RepositoryRoot 'global.json') | ConvertFrom-Json
if ($pin.sdk.rollForward -cne 'disable' -or $pin.sdk.version -cnotmatch '^\d+\.\d+\.\d+$' -or
    $pin.tools.dotnet -cne $pin.sdk.version) {
    throw 'global.json must specify one exact SDK version for both sdk.version and tools.dotnet with rollForward disabled.'
}
$originalHost = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $RepositoryRoot 'eng/build.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Build script has parse errors.' }
$functions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Initialize-PinnedSdk' }, $true))
if ($functions.Count -ne 1) { throw 'Expected one SDK initialization function.' }
$definition = $functions[0].Extent.Text
$root = Join-Path ([IO.Path]::GetTempPath()) ('build-sdk-controls-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
$cases = @(
    @{ name='resolved-patch'; current=0; lines=@('10.0.405'); fallback=0; local=@('10.0.404'); accept=$true; useLocal=$false },
    @{ name='resolved-exact'; current=0; lines=@('10.0.404'); fallback=0; local=@('10.0.404'); accept=$true; useLocal=$false },
    @{ name='fallback'; current=1; lines=@(); fallback=0; local=@('10.0.404'); accept=$true; useLocal=$true },
    @{ name='empty-current'; current=0; lines=@(); fallback=0; local=@('10.0.404'); accept=$false; useLocal=$false },
    @{ name='multiple-current'; current=0; lines=@('10.0.405','10.0.404'); fallback=0; local=@('10.0.404'); accept=$false; useLocal=$false },
    @{ name='failed-fallback'; current=1; lines=@(); fallback=1; local=@(); accept=$false; useLocal=$false },
    @{ name='empty-fallback'; current=1; lines=@(); fallback=0; local=@(); accept=$false; useLocal=$false },
    @{ name='multiple-fallback'; current=1; lines=@(); fallback=0; local=@('10.0.404','10.0.405'); accept=$false; useLocal=$false }
)
$shim = @'
if ($args.Count -ne 1 -or $args[0] -cne '--version') { throw 'Unexpected SDK probe arguments.' }
$reply = Get-Content "$PSScriptRoot/reply.json" -Raw | ConvertFrom-Json
@{ cwd=(Get-Location).Path; arguments=@($args) } | ConvertTo-Json -Compress | Add-Content "$PSScriptRoot/calls.jsonl"
$global:LASTEXITCODE = [int]$reply.code
foreach ($line in $reply.lines) { [string]$line }
'@
foreach ($case in $cases) {
    $fixture = Join-Path $root $case.name
    $localRoot = Join-Path $fixture '.dotnet'
    [void][IO.Directory]::CreateDirectory((Join-Path $localRoot 'sdk/10.0.404'))
    '{"sdk":{"version":"10.0.404","rollForward":"latestPatch"}}' | Set-Content (Join-Path $fixture 'global.json')
    foreach ($kind in @('current','fallback')) {
        $dir = Join-Path $fixture $kind
        [void][IO.Directory]::CreateDirectory($dir)
        $shim | Set-Content (Join-Path $dir 'dotnet.ps1')
        @{ code=$case[$kind]; lines=$(if ($kind -eq 'current') {$case.lines} else {$case.local}) } | ConvertTo-Json | Set-Content (Join-Path $dir 'reply.json')
    }
    $module = New-Module -ArgumentList @($definition,(Join-Path $fixture 'current/dotnet.ps1'),(Join-Path $fixture 'fallback/dotnet.ps1'),$localRoot) -ScriptBlock {
        param($definition,$current,$fallback,$localRoot)
        $script:current=$current; $script:fallback=$fallback; $script:localRoot=$localRoot
        function Get-Command {
            [CmdletBinding()] param([string]$Name,[object]$CommandType)
            if ($Name -cne 'dotnet') { throw 'Unexpected command lookup.' }
            [pscustomobject]@{Source=$script:current}
        }
        function Join-Path {
            [CmdletBinding()] param([string]$Path,[string]$ChildPath)
            if ($Path -eq $script:localRoot -and $ChildPath -in @('dotnet.exe','dotnet')) { return $script:fallback }
            Microsoft.PowerShell.Management\Join-Path @PSBoundParameters
        }
        function Invoke-WebRequest { throw 'Unexpected SDK download.' }
        . ([scriptblock]::Create($definition))
        # Invoke the bootstrap in module scope. Exporting the mocks redirects subsequent CI steps.
        Export-ModuleMember -Function @()
    }
    $before=@{PATH=$env:PATH;DOTNET_ROOT=$env:DOTNET_ROOT;DOTNET_MULTILEVEL_LOOKUP=$env:DOTNET_MULTILEVEL_LOOKUP}
    $location=(Get-Location).Path
    $exitBefore=$LASTEXITCODE
    try {
        $caught=$null
        try { & $module { param($fixture) Initialize-PinnedSdk -RepoRoot $fixture } $fixture } catch { $caught=$_ }
        if (($null -eq $caught) -ne $case.accept) { throw "Unexpected result for $($case.name): $caught" }
        if ((Get-Location).Path -cne $location) { throw 'SDK probing changed caller location.' }
        $calls=@(Get-ChildItem $fixture -Filter calls.jsonl -Recurse | ForEach-Object {Get-Content $_.FullName | ConvertFrom-Json})
        $expectedCalls=if ($case.current -eq 0) {1} else {2}
        if ($calls.Count -ne $expectedCalls -or @($calls | Where-Object cwd -ne $fixture).Count) { throw "Incorrect SDK probe calls for $($case.name)." }
        if ($case.useLocal) {
            if ($env:DOTNET_ROOT -ne $localRoot -or -not $env:PATH.StartsWith($localRoot+[IO.Path]::PathSeparator)) { throw 'Verified fallback was not selected.' }
        } else {
            foreach ($key in $before.Keys) { if ([Environment]::GetEnvironmentVariable($key) -cne $before[$key]) { throw "Unexpected environment mutation: $key" } }
        }
        Write-Host "PASS SDK selection: $($case.name)"
    } finally {
        foreach ($key in $before.Keys) { [Environment]::SetEnvironmentVariable($key,$before[$key]) }
        $global:LASTEXITCODE=$exitBefore
        Remove-Module $module -ErrorAction SilentlyContinue
    }
}
if ((Get-Command dotnet -CommandType Application | Select-Object -First 1).Source -cne $originalHost) {
    throw 'SDK controls changed dotnet command resolution.'
}
Write-Host "$($cases.Count) SDK selection controls passed. Evidence: $root"
