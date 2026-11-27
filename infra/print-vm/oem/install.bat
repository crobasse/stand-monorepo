@echo off
setlocal

mkdir C:\PrintSvc 2>nul
copy /Y C:\OEM\sync-printsvc.ps1 C:\PrintSvc\sync-printsvc.ps1 >nul

(
    echo @echo off
    echo powershell.exe -NoProfile -Command "Start-Process powershell.exe -Verb RunAs -Wait -ArgumentList '-NoProfile -ExecutionPolicy Bypass -File C:\PrintSvc\sync-printsvc.ps1'"
    echo pause
) > C:\Users\Public\Desktop\Sync-PrintSvc.bat

schtasks /Create /TN "SyncPrintSvc" /SC ONSTART /RU SYSTEM /RL HIGHEST /TR "powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\PrintSvc\sync-printsvc.ps1" /F >nul

powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\PrintSvc\sync-printsvc.ps1
exit /b 0
