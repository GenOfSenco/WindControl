$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot 'artifacts/dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$lab = Join-Path $PSScriptRoot ('artifacts/gateway-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $lab | Out-Null
$build = Join-Path $PSScriptRoot 'artifacts/native-server-build'
dotnet build -c Release --nologo -p:AutomaticallyUseReferenceAssemblyPackages=false -p:NuGetAudit=false -o $build
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try { $socket.Start(); $port = $socket.LocalEndpoint.Port } finally { $socket.Stop() }
$config = Join-Path $lab 'gateway-credentials.json'
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
try {
    $a = [byte[]]::new(32); $b = [byte[]]::new(32); $rng.GetBytes($a); $rng.GetBytes($b)
    @{ Url = "http://127.0.0.1:$port/"; OwnerSecret = [Convert]::ToHexString($a); ClientSecret = [Convert]::ToHexString($b) } |
        ConvertTo-Json -Compress | Set-Content -LiteralPath $config -Encoding UTF8
} finally { $rng.Dispose() }
$python = (Get-Command python).Source
$logs = Join-Path $lab 'server-log.txt'
$errorLog = Join-Path $lab 'server-errors.txt'
$gateway = Start-Process -FilePath $python -ArgumentList @('-I','-S','gateway.py','--config',('"'+$config+'"'),'--port',$port) `
    -PassThru -WindowStyle Hidden -RedirectStandardOutput $logs -RedirectStandardError $errorLog
try {
    $ready = $false
    for ($i=0; $i -lt 50; $i++) {
        if ($gateway.HasExited) { Get-Content -LiteralPath $errorLog; throw 'Gateway exited before listening' }
        if ((Get-Content -LiteralPath $logs -Raw) -match 'READY') { $ready=$true; break }
        Start-Sleep -Milliseconds 100
    }
    if (!$ready) { throw 'Gateway did not start' }
    $health = Invoke-RestMethod -Uri "http://127.0.0.1:$port/health" -NoProxy -TimeoutSec 5
    if ($health.protocol -ne 1) { throw 'Invalid health check reply' }
    $unauthorized = Invoke-WebRequest -Method Post -Uri "http://127.0.0.1:$port/v1/sessions" -NoProxy -SkipHttpErrorCheck -TimeoutSec 5
    if ([int]$unauthorized.StatusCode -ne 403) { throw 'Gateway accepted an unauthenticated session' }
    'PASS: gateway health endpoint and authentication'
    $test = Start-Process -FilePath (Join-Path $build 'WindControl.exe') -ArgumentList @('--test-gateway','--root',('"'+$lab+'"')) -Wait -PassThru -WindowStyle Hidden
    $report = Join-Path $lab 'gateway-test.txt'
    if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report; Copy-Item -LiteralPath $report -Destination 'artifacts/gateway-test.txt' -Force }
    if (Test-Path -LiteralPath (Join-Path $lab 'error.txt')) { Get-Content -LiteralPath (Join-Path $lab 'error.txt') }
    if ($test.ExitCode -ne 0) { Get-Content -LiteralPath $errorLog; exit $test.ExitCode }
} finally {
    if (!$gateway.HasExited) { $gateway.Kill(); $gateway.WaitForExit() }
}
