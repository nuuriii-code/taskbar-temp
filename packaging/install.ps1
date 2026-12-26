#requires -Version 5.1
# TaskbarTemp installer: installs the TaskbarTempSensors service (LocalSystem,
# reads CPU/GPU/RAM sensors) and the TaskbarTemp widget into Program Files with
# the logon Scheduled Task (normal user rights, no UAC).
# Works on a fresh PC: self-contained .NET runtime is inside payload\ (no .NET needed).
param([switch]$NoPause)
$ErrorActionPreference = 'Stop'

try {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) {
        $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
        if ($NoPause) { $argsList += '-NoPause' }
        Start-Process powershell -Verb RunAs -ArgumentList $argsList -Wait
        exit
    }
} catch {
    Write-Host 'Failed to start elevated installer:' $_.Exception.Message
    Start-Sleep -Seconds 5
    exit 1
}

$taskName = 'TaskbarTemp'
$svcName = 'TaskbarTempSensors'
$payload = Join-Path $PSScriptRoot 'payload'
$launcher = Join-Path $payload 'start_taskbar_temp.cmd'
if (-not (Test-Path $launcher)) { $launcher = Join-Path $PSScriptRoot 'start_taskbar_temp.cmd' }
$dist = Join-Path $PSScriptRoot 'dist'

# Support both layouts: package (payload\) and project (dist\ + packaging\cmd).
if (-not (Test-Path (Join-Path $payload 'TaskbarTemp.exe'))) {
    if (Test-Path (Join-Path $dist 'TaskbarTemp.exe')) {
        $payload = $dist

    } else {
        throw "TaskbarTemp.exe not found in $payload or $dist"
    }
}
if (-not (Test-Path $launcher)) { throw "Launcher not found: $launcher" }
if (-not (Test-Path (Join-Path $payload 'service\TaskbarTempService.exe'))) {
    throw "Sensor service not found: $payload\service\TaskbarTempService.exe"
}

$target = Join-Path $env:ProgramFiles 'TaskbarTemp'
$exe = Join-Path $target 'TaskbarTemp.exe'
$targetLauncher = Join-Path $target 'start_taskbar_temp.cmd'
$svcExe = Join-Path $target 'service\TaskbarTempService.exe'

Write-Host ''
Write-Host '  TaskbarTemp - temperatures on the Windows taskbar'
Write-Host '  =================================================='
Write-Host ''
Write-Host '  Installing to:' $target

Get-Process TaskbarTemp -ErrorAction SilentlyContinue | Stop-Process -Force
sc.exe stop $svcName 2>$null | Out-Null
Start-Sleep -Milliseconds 500

if (Test-Path $target) { Remove-Item -Path $target -Recurse -Force }
New-Item -ItemType Directory -Path $target -Force | Out-Null
Copy-Item -Path (Join-Path $payload '*') -Destination $target -Recurse -Force
Copy-Item -Path $launcher -Destination $targetLauncher -Force

# Explicit ACL: Administrators/SYSTEM full control, Users read and execute only.
& icacls.exe $target /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX" | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'icacls failed to set folder permissions' }

# Windows service for sensors (LocalSystem, auto start).
$svcBin = '"' + $svcExe + '"'
sc.exe delete $svcName 2>$null | Out-Null
sc.exe create $svcName binPath= $svcBin start= auto obj= LocalSystem DisplayName= 'TaskbarTemp: sensor service' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'sc create service failed' }
sc.exe description $svcName 'Reads CPU/GPU/RAM sensors for the TaskbarTemp widget (LocalSystem, no UAC for the UI).' | Out-Null
sc.exe failure $svcName reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
sc.exe start $svcName | Out-Null
Start-Sleep -Seconds 2
$svcState = (Get-Service -Name $svcName -ErrorAction SilentlyContinue).Status
if ($svcState -ne 'Running') { throw "Service $svcName did not start (state: $svcState)" }

# Desktop shortcut "Temperatures".
try {
    $ws = New-Object -ComObject WScript.Shell
    $desktop = [Environment]::GetFolderPath('Desktop')
    $shortcutPath = Join-Path $desktop 'Temperatures.lnk'
    $sc = $ws.CreateShortcut($shortcutPath)
    $sc.TargetPath = $exe
    $sc.WorkingDirectory = $target
    $sc.IconLocation = "$exe,0"
    $sc.Description = 'CPU and GPU temperatures on the taskbar'
    $sc.Save()
} catch { }

# Scheduled Task: starts the widget at logon with normal user rights; sensors come from the service.
$currentUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$cmdExe = Join-Path $env:SystemRoot 'System32\cmd.exe'
$cmdArgs = '/d /c "' + $targetLauncher + '"'

$action = New-ScheduledTaskAction -Execute $cmdExe -Argument $cmdArgs -WorkingDirectory $target
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $currentUser
$trigger.Delay = 'PT8S'
$principal = New-ScheduledTaskPrincipal -UserId $currentUser -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -MultipleInstances IgnoreNew `
    -RestartCount 3 `
    -RestartInterval (New-TimeSpan -Minutes 1) `
    -StartWhenAvailable

Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
    -Description 'TaskbarTemp: CPU and GPU temperature widget on the Windows taskbar' -Force | Out-Null
Start-ScheduledTask -TaskName $taskName
Start-Sleep -Seconds 3

$task = Get-ScheduledTask -TaskName $taskName
Write-Host ''
Write-Host ("  Installed: {0}" -f $target)
Write-Host ("  Sensor service: {0} (State={1}, LocalSystem)" -f $svcName, $svcState)
Write-Host ("  Autostart task: {0} (State={1}, RunLevel={2})" -f $taskName, $task.State, $task.Principal.RunLevel)
Write-Host '  Widget started. It will start automatically at logon.'
if (-not (Test-Path (Join-Path $env:ProgramFiles 'PawnIO'))) {
    Write-Host ''
    Write-Host '  NOTE: PawnIO driver not found. CPU temperature may show "--".'
    Write-Host '  Install PawnIO from https://github.com/namazso/PawnIO.Setup/releases'
    Write-Host '    PawnIO_setup.exe -install -silent'
    Write-Host '  then restart the widget (or reboot). GPU temperature works without it.'
}
Write-Host ''
Write-Host '  Done.'
if (-not $NoPause) {
    try {
        Write-Host '  Press any key to close...'
        $null = $Host.UI.RawUI.ReadKey('NoEcho,IncludeKeyDown')
    } catch { }
}
