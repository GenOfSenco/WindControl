$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot 'artifacts/dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$lab = Join-Path ([IO.Path]::GetTempPath()) ('WindControl-test-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Force -Path $lab | Out-Null
Write-Host "WindControl test workspace $lab"

$buildArgs = @('build', '-c', 'Release', '--nologo', '-p:AutomaticallyUseReferenceAssemblyPackages=false', '-p:NuGetAudit=false')
& dotnet @buildArgs '-o' (Join-Path $lab 'stable')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$baseline = Join-Path $lab 'baseline.exe'
Copy-Item -LiteralPath (Join-Path $lab 'stable/WindControl.exe') -Destination $baseline -Force
$version = [Reflection.AssemblyName]::GetAssemblyName($baseline).Version
$candidateVersion = '{0}.{1}.{2}' -f $version.Major, $version.Minor, ($version.Build + 1)
$brokenVersion = '{0}.{1}.{2}.0' -f $version.Major, $version.Minor, ($version.Build + 2)

& dotnet @buildArgs "-p:Version=$candidateVersion" '-o' (Join-Path $lab 'next')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item -LiteralPath (Join-Path $lab 'next/WindControl.exe') -Destination (Join-Path $lab 'candidate.exe') -Force

$source = Join-Path $lab 'Broken.cs'
@"
[assembly: System.Reflection.AssemblyVersion("$brokenVersion")]
internal static class Broken
{
    private static int Main() { return 7; }
}
"@ | Set-Content -LiteralPath $source
$output = Join-Path $lab 'broken.exe'
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET/Framework/v4.0.30319/csc.exe'
& $compiler /nologo /target:winexe ("/out:$output") $source
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$test = Start-Process -FilePath $baseline -ArgumentList '--test','--root',('"' + $lab + '"') -Wait -PassThru -WindowStyle Hidden
Get-Content -LiteralPath (Join-Path $lab 'verification.txt')
exit $test.ExitCode
