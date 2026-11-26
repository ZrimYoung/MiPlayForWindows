param(
    [string]$ExecutablePath,
    [string]$ReportPath,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (-not $ReportPath) { $ReportPath = Join-Path $projectRoot 'artifacts/winui3-validation/ui-validation.json' }
$ReportPath = [System.IO.Path]::GetFullPath($ReportPath)
if (-not $ExecutablePath) {
    if (-not $NoBuild) {
        $dotnet = if ($env:MIPLAY_DOTNET) { $env:MIPLAY_DOTNET } else { 'dotnet' }
        & $dotnet build (Join-Path $projectRoot 'src/MiPlay.Windows/MiPlay.Windows.csproj') -c Release -p:Platform=x64 -p:SelfContained=true
        if ($LASTEXITCODE -ne 0) { throw 'WinUI build failed.' }
    }
    $ExecutablePath = Join-Path $projectRoot 'src/MiPlay.Windows/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MiPlay.Windows.exe'
}
$ExecutablePath = (Resolve-Path -LiteralPath $ExecutablePath).Path
$reportDirectory = Split-Path -Parent $ReportPath
[System.IO.Directory]::CreateDirectory($reportDirectory) | Out-Null
# Stale success must never satisfy a failed or prematurely exited test process.
if (Test-Path -LiteralPath $ReportPath) { Remove-Item -LiteralPath $ReportPath }
$testProcess = Start-Process -FilePath $ExecutablePath -WorkingDirectory (Split-Path -Parent $ExecutablePath) `
    -ArgumentList @('--validation-report', ('"{0}"' -f $ReportPath)) -WindowStyle Hidden -PassThru `
    -RedirectStandardOutput (Join-Path $reportDirectory 'ui.stdout.log') `
    -RedirectStandardError (Join-Path $reportDirectory 'ui.stderr.log')
if (-not $testProcess.WaitForExit(30000)) {
    Stop-Process -Id $testProcess.Id -Force
    throw 'WinUI validation timed out; its test process was stopped.'
}
if (-not (Test-Path -LiteralPath $ReportPath)) { throw "WinUI validation exited without a report: $($testProcess.ExitCode)" }
$report = Get-Content -LiteralPath $ReportPath -Raw | ConvertFrom-Json
if ($testProcess.ExitCode -ne 0 -or -not $report.passed) { throw "WinUI validation failed: $($report.failure)" }
Write-Output "WinUI validation passed: $($report.checks.Count) checks; capture calls: $($report.captureCalls)."
Write-Output $ReportPath
