[CmdletBinding()]
param([switch] $InterfaceOnly, [switch] $SkipBuild)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$build = Join-Path $PSScriptRoot 'Build.ps1'
if (!$SkipBuild) { & $build }
$program = & $build -PathOnly
if (!(Test-Path -LiteralPath $program -PathType Leaf)) { throw 'No portable release to verify. Run scripts\Build.ps1 first.' }
$output = Join-Path $root ('artifacts\checks\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $output -Force | Out-Null
$resultPath = Join-Path $output 'results.json'
$arguments = '--smoke --output "' + $output + '"'
if ($InterfaceOnly) { $arguments += ' --interface-only' }
if ([Environment]::UserInteractive) {
    $process = Start-Process -FilePath $program -ArgumentList $arguments -PassThru
    if (!$process.WaitForExit(120000)) { Stop-Process -Id $process.Id; throw 'Desktop recording verification timed out.' }
} else {
    # Screen capture needs the user's real desktop, not the isolated Windows service session.
    $taskName = 'ScrRecorder-Verify-' + [Guid]::NewGuid().ToString('N')
    $principal = New-ScheduledTaskPrincipal -UserId ([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive -RunLevel Limited
    $action = New-ScheduledTaskAction -Execute $program -Argument $arguments -WorkingDirectory (Split-Path $program -Parent)
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Minutes 2) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    try {
        Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings | Out-Null
        $started = Get-Date
        Start-ScheduledTask -TaskName $taskName
        while (!(Test-Path $resultPath)) {
            Start-Sleep -Milliseconds 500
            $task = Get-ScheduledTask -TaskName $taskName
            $info = Get-ScheduledTaskInfo -TaskName $taskName
            if (Test-Path $resultPath) { break }
            if ($info.LastRunTime -ge $started.AddSeconds(-2) -and $task.State -eq 'Ready' -and $info.LastTaskResult -ne 267011) {
                throw "Desktop check exited before writing its result (exit $($info.LastTaskResult)). See %LOCALAPPDATA%\ScrRecorder logs."
            }
            if (((Get-Date) - $started).TotalSeconds -gt 120) { throw 'Desktop recording verification timed out.' }
        }
    } finally {
        $running = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($running -and $running.State -eq 'Running' -and !(Test-Path $resultPath)) { Stop-ScheduledTask -TaskName $taskName }
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    }
}
if (!(Test-Path $resultPath)) { throw 'The desktop check produced no result.' }
$result = Get-Content -Raw -LiteralPath $resultPath | ConvertFrom-Json
$result.Cases | ForEach-Object {
    if ($_.Passed) { Write-Output ("PASS " + $_.Name + ' [' + $_.Encoder + ']') }
    else { Write-Output ("FAIL " + $_.Name + ': ' + $_.Error) }
}
Write-Output "Evidence: $output"
if (!$result.Passed) { throw "Recording verification failed ($($result.Failures) cases)." }
if ($InterfaceOnly) { Write-Output 'PASS: interface and encoder checks only; no desktop or system audio captured.' }
else { Write-Output 'PASS: actual capture, codec identities, system-rendered audio, silent audio clock, and changing desktop frames.' }
