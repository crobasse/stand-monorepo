$ErrorActionPreference = "Stop"

$SourceDir = "\\host.lan\Data\print-svc"
$InstallDir = "C:\PrintSvc"
$TaskName = "PrintSvc"
$ExePath = Join-Path $InstallDir "PrintSvc.exe"
$LogFile = Join-Path $InstallDir "sync.log"

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
try { Start-Transcript -Path $LogFile -Append -Force | Out-Null } catch {}

$TargetUser = (Get-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon" -Name "DefaultUserName" -ErrorAction SilentlyContinue).DefaultUserName
if ([string]::IsNullOrWhiteSpace($TargetUser)) {
    $TargetUser = "standadmin"
}

try {
    # Tell Windows the QEMU/KVM hardware RTC is in UTC (matches Linux host, prevents S3 RequestTimeTooSkewed)
    Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Control\TimeZoneInformation" -Name "RealTimeIsUniversal" -Value 1 -Type DWord -ErrorAction SilentlyContinue
    Start-Service w32time -ErrorAction SilentlyContinue
    w32tm /resync /force 2>$null | Out-Null

    # Remove legacy LocalSystem Windows Service (Fujifilm DX100 driver fails under Session 0 SYSTEM)
    $legacySvc = Get-Service -Name $TaskName -ErrorAction SilentlyContinue
    if ($legacySvc) {
        Write-Host "Removing legacy LocalSystem service $TaskName..."
        if ($legacySvc.Status -ne "Stopped") {
            Stop-Service -Name $TaskName -Force -ErrorAction SilentlyContinue
            try { $legacySvc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15)) } catch {}
        }
        & sc.exe delete $TaskName | Out-Null
    }

    Write-Host "Waiting for $SourceDir..."
    $ready = $false
    for ($i = 0; $i -lt 60; $i++) {
        if (Test-Path (Join-Path $SourceDir "PrintSvc.exe")) {
            $ready = $true
            break
        }
        Start-Sleep -Seconds 2
    }

    if (-not $ready) {
        Write-Warning "Source $SourceDir not reachable after 120s; ensuring existing task is running."
        return
    }

    # Stop any running PrintSvc task/process before syncing binaries
    Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    Get-Process -Name "PrintSvc" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1

    Write-Host "Syncing PrintSvc from $SourceDir to $InstallDir..."
    # /MIR purges obsolete DLLs from previous builds while preserving this script, sync.log, and ./tmp
    robocopy $SourceDir $InstallDir /MIR /XF sync-printsvc.ps1 sync.log /XD tmp /R:3 /W:2 | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy failed with exit code $LASTEXITCODE"
    }

    Write-Host "Registering interactive logon task $TaskName for user '$TargetUser'..."
    $action = New-ScheduledTaskAction -Execute $ExePath -WorkingDirectory $InstallDir
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $TargetUser
    $principal = New-ScheduledTaskPrincipal -UserId $TargetUser -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet `
        -AllowStartIfOnBatteries `
        -DontStopIfGoingOnBatteries `
        -ExecutionTimeLimit ([TimeSpan]::Zero) `
        -RestartCount 999 `
        -RestartInterval (New-TimeSpan -Minutes 1) `
        -MultipleInstances IgnoreNew

    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
} finally {
    # Start immediately if the interactive user session is already logged in (otherwise AtLogOn starts it)
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
        Write-Host "Starting $TaskName..."
        Start-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
        $proc = Get-Process -Name "PrintSvc" -ErrorAction SilentlyContinue
        if ($proc) {
            Write-Host "PrintSvc is running (PID=$($proc.Id)) as '$TargetUser'."
        } else {
            Write-Host "Task $TaskName registered; will start automatically at '$TargetUser' logon."
        }
    }
    try { Stop-Transcript | Out-Null } catch {}
}
