# scripts/install.ps1 after the copy: it reads the saved port from an agent that takes a moment to write it, and waits
# for a slow first start. The stand-in agent is a Windows program, as the real one: PowerShell only waits for those
# when their output is piped. Nothing real is stopped, started or linked in the Start Menu.
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot '../scripts/install.ps1'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('phonebox-start-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
$oldLocalAppData = $env:LOCALAPPDATA
$source = Join-Path $fixture 'agent.cs'
$agent = Join-Path $fixture 'agent.exe'
@'
static class Agent {
    static void Main(string[] args) {
        System.Threading.Thread.Sleep(700);
        System.IO.File.WriteAllText(args[System.Array.IndexOf(args, "--write-port") + 1], "saved=18999\nport=18999\n");
    }
}
'@ | Set-Content -LiteralPath $source -Encoding ascii
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /target:winexe "/out:$agent" $source
if ($LASTEXITCODE) { throw 'The stand-in agent did not compile' }

$fakeState = [pscustomobject]@{ Failures = 0; Tries = 0; Urls = @(); Said = @(); Warned = @() }
function Get-Process { }
function Stop-Process { param([Parameter(ValueFromPipeline)]$InputObject, [switch]$Force) process { throw 'Nothing should be stopped' } }
function Start-Process { }
function Start-Sleep { }
function Remove-Item {
    param($Path, $LiteralPath, [switch]$Recurse, [switch]$Force, $ErrorAction)
    # the installer cleans the real Startup folder, which LOCALAPPDATA does not redirect
    if ("$Path$LiteralPath" -like '*DeskAgent.lnk') { return }
    Microsoft.PowerShell.Management\Remove-Item @PSBoundParameters
}
function New-Object {
    $link = [pscustomobject]@{ TargetPath = ''; WorkingDirectory = ''; Description = '' }
    $link | Add-Member ScriptMethod Save { }
    [pscustomobject]@{ Link = $link } | Add-Member ScriptMethod CreateShortcut { $this.Link } -PassThru
}
function dotnet {
    $all = @($args)
    $stage = $all[[array]::IndexOf($all, '-o') + 1]
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    Copy-Item -LiteralPath $agent -Destination (Join-Path $stage 'PhoneBoxAgent.exe')
    $global:LASTEXITCODE = 0
}
function Invoke-RestMethod {
    param($Uri, $TimeoutSec)
    $fakeState.Tries++
    $fakeState.Urls += "$Uri"
    if ($fakeState.Tries -le $fakeState.Failures) { throw 'connection refused' }
}
function Write-Host { param($Object) $fakeState.Said += "$Object" }
function Write-Warning { param($Message) $fakeState.Warned += "$Message" }

try {
    $env:LOCALAPPDATA = $fixture
    foreach ($case in @(@{ Failures = 0; Up = $true }, @{ Failures = 8; Up = $true }, @{ Failures = 1000; Up = $false })) {
        $fakeState.Failures = $case.Failures
        $fakeState.Tries = 0
        $fakeState.Urls = @(); $fakeState.Said = @(); $fakeState.Warned = @()
        & $installer
        $name = "agent that refuses $($case.Failures) time(s)"
        $other = @($fakeState.Urls | Where-Object { $_ -ne 'http://127.0.0.1:18999/api/info' })
        if ($other) { throw "${name}: the saved port was not used: $($other[0]) | $($fakeState.Warned -join ' | ')" }
        $running = @($fakeState.Said -match '^PhoneBox is running\. Settings: http://127\.0\.0\.1:18999 ').Count
        $silent = @($fakeState.Warned -match 'did not respond').Count
        if ($running -ne [int]$case.Up -or $silent -ne [int](-not $case.Up) -or $fakeState.Warned.Count -ne $silent) {
            throw "${name}: running $running, warnings: $($fakeState.Warned -join ' | ')"
        }
    }
    'PASS: the saved port is read once the agent wrote it, and a slow first start is waited for'
} finally {
    $env:LOCALAPPDATA = $oldLocalAppData
    # a stand-in that was not waited for still holds its file; that must not hide the failure above
    Remove-Item -LiteralPath $fixture -Recurse -Force -ErrorAction SilentlyContinue
}
