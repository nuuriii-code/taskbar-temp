#requires -Version 5.1
# Removes the TaskbarTemp logon task and the TaskbarTempSensors service.
# With -RemoveFiles also deletes C:\Program Files\TaskbarTemp and stops the widget.
param([switch]$RemoveFiles)
$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw 'Run this script as administrator.' }

$taskName = 'TaskbarTemp'
$svcName = 'TaskbarTempSensors'
if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    Write-Host ("Task '{0}' removed: autostart disabled." -f $taskName)
} else {
    Write-Host ("Task '{0}' does not exist: autostart already disabled." -f $taskName)
}

if (Get-Service -Name $svcName -ErrorAction SilentlyContinue) {
    sc.exe stop $svcName 2>$null | Out-Null
    Start-Sleep -Milliseconds 700
    sc.exe delete $svcName 2>$null | Out-Null
    Write-Host ("Service '{0}' removed." -f $svcName)
} else {
    Write-Host ("Service '{0}' does not exist." -f $svcName)
}

if ($RemoveFiles) {
    Get-Process TaskbarTemp -ErrorAction SilentlyContinue | Stop-Process -Force
    $target = Join-Path $env:ProgramFiles 'TaskbarTemp'
    if (Test-Path $target) {
        Remove-Item -Path $target -Recurse -Force
        Write-Host ("Removed {0}" -f $target)
    }
}
