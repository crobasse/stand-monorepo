#Requires -RunAsAdministrator
param(
    [string]$InstallDir = "C:\PrintSvc",
    [string]$BrokerHost = "localhost",
    [int]$BrokerPort = 5672,
    [string]$BrokerUser = "photostand",
    [string]$BrokerPassword = "",
    [string]$BrokerExchange = "photostand",
    [string]$StorageEndpoint = "localhost:9000",
    [string]$StorageAccessKey = "photostand",
    [string]$StorageSecretKey = "",
    [string]$StorageBucket = "photostand",
    [bool]$StorageUseSSL = $false,
    [string]$PrinterName = "",
    [double]$PaperWidthInches = 6.0,
    [double]$PaperHeightInches = 4.0,
    [switch]$ForceConfig
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$ServiceName = "PrintSvc"

function Read-RequiredSecret([string]$Value, [string]$PromptLabel) {
    if (-not [string]::IsNullOrWhiteSpace($Value)) {
        return $Value
    }
    $sec = Read-Host -Prompt $PromptLabel -AsSecureString
    $ptr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec)
    try {
        $plain = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
    }
    finally {
        [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
    }
    if ([string]::IsNullOrWhiteSpace($plain)) {
        throw "$PromptLabel is required."
    }
    return $plain
}

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne "Stopped") {
    Write-Host "Stopping existing $ServiceName service..."
    Stop-Service -Name $ServiceName -Force -ErrorAction Stop
    $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15))
}

Write-Host "Publishing PrintSvc (win-x64 self-contained) to $InstallDir..."
dotnet publish (Join-Path $RepoRoot "src\PrintSvc\PrintSvc.csproj") `
    -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $InstallDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$LocalConfigPath = Join-Path $InstallDir "appsettings.local.json"
if ($ForceConfig -or -not (Test-Path $LocalConfigPath)) {
    $resolvedBrokerPass = Read-RequiredSecret $BrokerPassword "RabbitMQ Password (RABBITMQ_PASS)"
    $resolvedStorageSecret = Read-RequiredSecret $StorageSecretKey "S3 Secret Key (S3_SECRET_KEY)"

    Write-Host "Writing $LocalConfigPath..."
    @{
        Broker = @{
            Host = $BrokerHost
            Port = $BrokerPort
            Username = $BrokerUser
            Password = $resolvedBrokerPass
            Exchange = $BrokerExchange
            JobsQueue = "print.jobs"
            ResultsQueue = "print.status"
            PrefetchCount = 1
        }
        Storage = @{
            Endpoint = $StorageEndpoint
            AccessKey = $StorageAccessKey
            SecretKey = $resolvedStorageSecret
            Bucket = $StorageBucket
            TempDirectory = "./tmp/"
            UseSSL = $StorageUseSSL
            RequestTimeoutSeconds = 30
        }
        Printing = @{
            PrinterName = $PrinterName
            PaperWidthInches = $PaperWidthInches
            PaperHeightInches = $PaperHeightInches
            JobTimeoutSeconds = 180
        }
    } | ConvertTo-Json -Depth 4 | Set-Content -Path $LocalConfigPath -Encoding UTF8
}

$ExePath = Join-Path $InstallDir "PrintSvc.exe"
if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
    Write-Host "Creating Windows service $ServiceName..."
    & sc.exe create $ServiceName binPath= "$ExePath" start= auto depend= Spooler | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe create failed with exit code $LASTEXITCODE" }
    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe failure failed with exit code $LASTEXITCODE" }
} else {
    & sc.exe config $ServiceName binPath= "$ExePath" start= auto depend= Spooler | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe config failed with exit code $LASTEXITCODE" }
}

Write-Host "Starting $ServiceName..."
Start-Service -Name $ServiceName
Get-Service -Name $ServiceName
