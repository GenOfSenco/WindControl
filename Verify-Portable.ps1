$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot 'artifacts/dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$lab = Join-Path $PSScriptRoot ('artifacts/portable-test-' + [guid]::NewGuid().ToString('N'))
$state = Join-Path $lab 'state'
New-Item -ItemType Directory -Force -Path $state | Out-Null

$build = Join-Path $PSScriptRoot 'artifacts/portable-build'
dotnet build -c Release --nologo -p:AutomaticallyUseReferenceAssemblyPackages=false -p:NuGetAudit=false -o $build
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$exe = Join-Path $build 'WindControl.exe'
$newer = Join-Path $lab 'candidate'
dotnet build -c Release --nologo -p:AutomaticallyUseReferenceAssemblyPackages=false -p:NuGetAudit=false -p:Version=0.1.3 -o $newer
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$python = (Get-Command python).Source
$key = [System.Security.Cryptography.RSA]::Create(3072)
try {
    $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=WindControl loopback test',$key,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,[System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5),[DateTimeOffset]::UtcNow.AddDays(1))
    try {
        [IO.File]::WriteAllText((Join-Path $state 'certificate.pem'),$cert.ExportCertificatePem())
        [IO.File]::WriteAllText((Join-Path $state 'certificate-key.pem'),$key.ExportPkcs8PrivateKeyPem())
    } finally { $cert.Dispose() }
} finally { $key.Dispose() }

$port = 45543
$signing = Join-Path $lab 'signing'
$keyProcess = Start-Process -FilePath $exe -ArgumentList @('--keygen','--root',('"'+$signing+'"')) -Wait -PassThru -WindowStyle Hidden
if ($keyProcess.ExitCode -ne 0) { exit $keyProcess.ExitCode }
$publicKey = Join-Path $signing 'release.public.xml'
$privateKey = Join-Path $signing 'release.private.xml'
& $python -I -S relay.py init --state $state --app $exe --public-host 127.0.0.1 --port $port --devices Left Right --update-key $publicKey
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$publishArgs = @('--publish',('"'+(Join-Path $newer 'WindControl.exe')+'"'),'--key',('"'+$privateKey+'"'),'--releases',('"'+(Join-Path $state 'releases')+'"'))
$publisher = Start-Process -FilePath $exe -ArgumentList $publishArgs -Wait -PassThru -WindowStyle Hidden
if ($publisher.ExitCode -ne 0) { exit $publisher.ExitCode }
Expand-Archive -LiteralPath (Join-Path $state 'clients/WindControl-device-1.zip') -DestinationPath (Join-Path $lab 'left')
Expand-Archive -LiteralPath (Join-Path $state 'clients/WindControl-device-2.zip') -DestinationPath (Join-Path $lab 'right')
$env:PYTHONASYNCIODEBUG = '1'
$server = Start-Process -FilePath $python -ArgumentList @('-I','-S','relay.py','serve','--state',('"'+$state+'"'),'--bind','127.0.0.1') `
    -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $lab 'relay.log') -RedirectStandardError (Join-Path $lab 'relay-error.log')
try {
    $ready = $false
    for ($i = 0; $i -lt 50; $i++) {
        if ($server.HasExited) { Get-Content -LiteralPath (Join-Path $lab 'relay-error.log'); throw 'Relay failed to start' }
        if ((Get-Content -LiteralPath (Join-Path $lab 'relay.log') -Raw) -match 'READY') { $ready = $true; break }
        Start-Sleep -Milliseconds 100
    }
    if (!$ready) { throw 'Relay did not signal readiness' }
    $client = Start-Process -FilePath $exe -ArgumentList @('--test-portable','--root',('"'+$lab+'"')) -Wait -PassThru -WindowStyle Hidden
    $log = Join-Path $lab 'portable-test.txt'
    Get-Content -LiteralPath $log
    Copy-Item -LiteralPath $log -Destination (Join-Path $PSScriptRoot 'artifacts/portable-test.txt') -Force
    if ($client.ExitCode -ne 0) { Get-Content -LiteralPath (Join-Path $lab 'relay-error.log'); exit $client.ExitCode }
} finally {
    if (!$server.HasExited) { Stop-Process -Id $server.Id; $server.WaitForExit() }
}
