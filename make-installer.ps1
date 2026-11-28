# Clipper 설치 파일(dist\ClipperSetup.exe)을 만듭니다.
#
#   powershell -ExecutionPolicy Bypass -File make-installer.ps1
#   powershell -ExecutionPolicy Bypass -File make-installer.ps1 -FrameworkDependent
#
# 기본은 .NET이 없는 PC에서도 도는 파일 하나짜리(크기가 큼)이고, -FrameworkDependent를 붙이면
# .NET 10 데스크톱 런타임이 깔린 PC용의 작은 파일을 만듭니다.
# 만들어진 ClipperSetup.exe를 실행하면 설치 여부를 묻고, 사용자 폴더에 설치한 뒤 시작 메뉴에 등록합니다.
# 설정과 클립은 프로그램 폴더 밖에 있으므로 새 버전을 덮어 설치해도 그대로 남습니다.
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
