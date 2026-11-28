# dist\ClipperSetup.exe를 만듭니다.
#
#   powershell -ExecutionPolicy Bypass -File make-installer.ps1
#   powershell -ExecutionPolicy Bypass -File make-installer.ps1 -FrameworkDependent
#
# 기본: .NET 런타임 포함 (파일 큼)
# -FrameworkDependent: .NET 10 데스크톱 런타임이 설치된 PC용 (파일 작음)
param([switch]$FrameworkDependent)

$ErrorActionPreference = 'Stop'
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }
$out = Join-Path $PSScriptRoot 'dist'
$publish = Join-Path $out 'publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

$options = @('publish', (Join-Path $PSScriptRoot 'Clipper\Clipper.csproj'), '-c', 'Release', '-r', 'win-x64',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:DebugType=none', '-o', $publish, '--nologo', '-v', 'quiet')
if ($FrameworkDependent) { $options += '--self-contained=false' }
else { $options += @('--self-contained=true', '-p:EnableCompressionInSingleFile=true') }

& $dotnet @options
if ($LASTEXITCODE -ne 0) { throw "publish failed ($LASTEXITCODE)" }

$setup = Join-Path $out 'ClipperSetup.exe'
Copy-Item (Join-Path $publish 'Clipper.exe') $setup -Force
'{0}  ({1:0.0} MB)' -f $setup, ((Get-Item $setup).Length / 1MB)
