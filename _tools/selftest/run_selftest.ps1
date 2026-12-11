param(
    [switch]$RestartGame,
    [int]$TimeoutSec = 480
)

$ErrorActionPreference = 'Stop'
$mod = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$py = 'D:\temp\opencode\mcp\wcumcp\venv\Scripts\python.exe'
$log = Join-Path $env:LOCALAPPDATA '..\LocalLow\Freehold Games\CavesOfQud\Player.log'
$log = [IO.Path]::GetFullPath($log)

if (-not (Test-Path $py)) { throw "python not found: $py" }

Write-Host '[1/3] build_input...'
& $py (Join-Path $PSScriptRoot 'build_input.py')
if ($LASTEXITCODE -ne 0) { throw 'build_input failed' }

$out = Join-Path $mod 'selftest_output.json'
Remove-Item $out -ErrorAction SilentlyContinue

if ($RestartGame) {
    Write-Host '[2/3] restart game...'
    Get-Process CoQ -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 3
    Start-Process 'steam://rungameid/333640'
}

Write-Host '[2/3] waiting for SELFTEST in Player.log...'
$deadline = (Get-Date).AddSeconds($TimeoutSec)
$found = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    if (Test-Path $out) { $found = $true; break }
    if (Test-Path $log) {
        try {
            $fs = [IO.File]::Open($log, 'Open', 'Read', 'ReadWrite')
            $sr = New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)
            $t = $sr.ReadToEnd(); $sr.Close(); $fs.Close()
            if ($t -match 'SELFTEST failed') { throw 'selftest failed (see Player.log)' }
        } catch [System.IO.IOException] { }
    }
}

if (-not (Test-Path $out)) { throw 'selftest_output.json not found (timeout)' }

Write-Host '[3/3] analyze...'
& $py (Join-Path $PSScriptRoot 'analyze.py')
Write-Host 'done.'
