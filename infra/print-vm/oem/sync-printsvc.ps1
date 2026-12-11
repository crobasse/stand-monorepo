$ErrorActionPreference = "Stop"

$SourceDir = "\\host.lan\Data\print-svc"
$InstallDir = "C:\PrintSvc"
$ServiceName = "PrintSvc"
$ExePath = Join-Path $InstallDir "PrintSvc.exe"
$LogFile = Join-Path $InstallDir "sync.log"

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
try { Start-Transcript -Path $LogFile -Append -Force | Out-Null } catch {}

try {
    # Tell Windows the QEMU/KVM hardware RTC is in UTC (matches Linux host, prevents S3 RequestTimeTooSkewed)
    Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Control\TimeZoneInformation" -Name "RealTimeIsUniversal" -Value 1 -Type DWord -ErrorAction SilentlyContinue
    Start-Service w32time -ErrorAction SilentlyContinue
    w32tm /resync /force 2>$null | Out-Null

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
        Write-Warning "Source $SourceDir not reachable after 120s; ensuring existing service is running."
        return
    }

    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne "Stopped") {
        Write-Host "Stopping $ServiceName..."
        Stop-Service -Name $ServiceName -Force -ErrorAction Stop
        $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15))
    }

    # Stop any leftover interactive PrintSvc.exe process so robocopy does not fail on locked files
    Get-Process -Name "PrintSvc" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

    Write-Host "Syncing PrintSvc from $SourceDir to $InstallDir..."
    # /MIR purges obsolete DLLs from previous builds while preserving this script, sync.log, and ./tmp
    robocopy $SourceDir $InstallDir /MIR /XF sync-printsvc.ps1 sync.log /XD tmp /R:3 /W:2 | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy failed with exit code $LASTEXITCODE"
    }

    if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
        Write-Host "Creating Windows service $ServiceName..."
        & sc.exe create $ServiceName "binPath= `"$ExePath`"" start= auto depend= Spooler | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "sc.exe create failed with exit code $LASTEXITCODE"
        }
    } else {
        & sc.exe config $ServiceName "binPath= `"$ExePath`"" start= auto depend= Spooler | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "sc.exe config failed with exit code $LASTEXITCODE"
        }
    }

    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe failure failed with exit code $LASTEXITCODE"
    }
} finally {
    # Always ensure PrintSvc is running even if sync encountered a transient error at boot
    $existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($existing -and $existing.Status -ne "Running") {
        Write-Host "Starting $ServiceName..."
        Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
    }
    $final = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($final) {
        Write-Host "Service $ServiceName status: $($final.Status)"
    }
    try { Stop-Transcript | Out-Null } catch {}
}
