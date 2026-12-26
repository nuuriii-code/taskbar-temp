#requires -Version 5.1
# Installs TaskbarTemp:
#   - TaskbarTempSensors: a LocalSystem Windows service that reads CPU/GPU/RAM
#     sensors (PawnIO + LibreHardwareMonitor) and serves them over a named pipe;
#   - TaskbarTemp: the taskbar widget (asInvoker, no UAC), started at logon.
# Run this script as administrator.
param([switch]$NoPause)
$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw 'Run this script as administrator.' }

$taskName = 'TaskbarTemp'
$svcName = 'TaskbarTempSensors'
$src = Join-Path $PSScriptRoot 'dist'
$svcSrc = Join-Path $src 'service'
$launcherSrc = Join-Path $PSScriptRoot 'packaging\start_taskbar_temp.cmd'
$target = Join-Path $env:ProgramFiles 'TaskbarTemp'
$exe = Join-Path $target 'TaskbarTemp.exe'
$svcExe = Join-Path $target 'service\TaskbarTempService.exe'
$launcher = Join-Path $target 'start_taskbar_temp.cmd'

if (-not (Test-Path (Join-Path $src 'TaskbarTemp.exe'))) { throw "Not found: $src\TaskbarTemp.exe (publish first)" }
if (-not (Test-Path (Join-Path $svcSrc 'TaskbarTempService.exe'))) { throw "Not found: $svcSrc\TaskbarTempService.exe (publish service first)" }
if (-not (Test-Path $launcherSrc)) { throw "Not found: $launcherSrc" }

# Stop the running widget and the old service if present.
Get-Process TaskbarTemp -ErrorAction SilentlyContinue | Stop-Process -Force
sc.exe stop $svcName 2>$null | Out-Null
Start-Sleep -Milliseconds 700

# Deploy to a folder that regular (non-elevated) processes cannot modify.
if (Test-Path $target) { Remove-Item -Path $target -Recurse -Force }
New-Item -ItemType Directory -Path $target -Force | Out-Null
Copy-Item -Path (Join-Path $src '*') -Destination $target -Recurse -Force
Copy-Item -Path $launcherSrc -Destination $launcher -Force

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

# Point a desktop shortcut (if any) from the old build folder to the installed exe.
try {
    $ws = New-Object -ComObject WScript.Shell
    $desktop = [Environment]::GetFolderPath('Desktop')
    foreach ($f in Get-ChildItem -Path $desktop -Filter *.lnk -ErrorAction SilentlyContinue) {
        try {
            $sc = $ws.CreateShortcut($f.FullName)
            if ($sc.TargetPath -and $sc.TargetPath.Equals($exe, [StringComparison]::OrdinalIgnoreCase)) {
                $sc.TargetPath = $exe
                $sc.WorkingDirectory = $target
                $sc.IconLocation = "$exe,0"
                $sc.Save()
            } elseif ($f.Name -eq 'Temperatures.lnk') {
                $sc.TargetPath = $exe
                $sc.WorkingDirectory = $target
                $sc.IconLocation = "$exe,0"
                $sc.Save()
            }
        } catch { }
    }
} catch { }

# Logon task for the widget: normal user rights (no UAC); sensors come from the service.
$currentUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
$cmdExe = Join-Path $env:SystemRoot 'System32\cmd.exe'
$cmdArgs = '/d /c "' + $launcher + '"'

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

Register-ScheduledTask -TaskName $taskName `
    -Action $action `
    -Trigger $trigger `
    -Principal $principal `
    -Settings $settings `
    -Description 'TaskbarTemp: CPU and GPU temperature widget on the Windows taskbar' `
    -Force | Out-Null

Start-ScheduledTask -TaskName $taskName
Start-Sleep -Seconds 2

$task = Get-ScheduledTask -TaskName $taskName
Write-Host ("Installed to {0}" -f $target)
Write-Host ("Service '{0}': State={1}, StartMode=Auto, Account=LocalSystem" -f $svcName, $svcState)
Write-Host ("Task '{0}' registered: State={1}, User={2}, RunLevel={3}, Run={4} {5}" -f $taskName, $task.State, $currentUser, $task.Principal.RunLevel, $cmdExe, $cmdArgs)
