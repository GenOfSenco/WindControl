param(
    [string] $PublicHost,
    [int] $Port = 8443,
    [string] $Bind = '0.0.0.0',
    [string[]] $Devices = @('Устройство 1','Устройство 2','Устройство 3','Устройство 4','Устройство 5')
)

$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$python = Get-Command python -ErrorAction SilentlyContinue
if (!$python) { throw 'На сервере нужен Python 3.9 или новее. На клиентских ПК он не нужен.' }
$state = Join-Path $PSScriptRoot 'state'
if (!(Test-Path -LiteralPath (Join-Path $state 'server.json'))) {
    if (!$PublicHost) { $PublicHost = Read-Host 'Публичный IP или DNS-имя сервера без https:// и без порта' }
    if (!$PublicHost) { throw 'Укажите публичный IP или DNS-имя, доступное клиентам.' }
    $argsInit = @('relay.py','init','--public-host',$PublicHost,'--port',$Port,'--devices') + $Devices
    if (Test-Path -LiteralPath 'release.public.xml') { $argsInit += @('--update-key','release.public.xml') }
    if (!(Get-Command openssl -ErrorAction SilentlyContinue)) {
        if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Для первого запуска используйте PowerShell 7 либо установите OpenSSL на сервере.' }
        New-Item -ItemType Directory -Force -Path $state | Out-Null
        $keyPath = Join-Path $state 'certificate-key.pem'
        $certPath = Join-Path $state 'certificate.pem'
        if (!(Test-Path -LiteralPath $certPath) -and !(Test-Path -LiteralPath $keyPath)) {
            $rsa = [System.Security.Cryptography.RSA]::Create(3072)
            try {
                $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=WindControl relay',$rsa,
                    [System.Security.Cryptography.HashAlgorithmName]::SHA256,[System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
                $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5),[DateTimeOffset]::UtcNow.AddYears(10))
                try {
                    [IO.File]::WriteAllText($keyPath,$rsa.ExportPkcs8PrivateKeyPem())
                    [IO.File]::WriteAllText($certPath,$cert.ExportCertificatePem())
                } finally { $cert.Dispose() }
            } finally { $rsa.Dispose() }
        }
    }
    & $python.Source -I -S @argsInit
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
& $python.Source -I -S relay.py serve --bind $Bind
exit $LASTEXITCODE
