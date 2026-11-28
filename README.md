# Clipper

Valorant 클립 녹화기입니다. Overwolf 없이 돌아갑니다.

화면을 계속 녹화하고 있다가 단축키를 누르거나 킬/데스가 잡히면 직전 15~120초를 MP4로 저장합니다.

## 기능

- 리플레이 버퍼: NVENC, AMF, QSV, x264 / AV1, HEVC, H.264
- 킬·데스 자동 클립. 게임을 끄면 그 판의 킬 클립을 하나로 합쳐 줍니다.
- 오버레이: OBS 브라우저 소스 URL, 이미지/GIF/영상, 텍스트. 킬 직후에만 띄울 수도 있습니다.
- 오버레이는 녹화에 바로 넣거나, 따로 녹화해 두고 나중에 위치를 바꿔 합성할 수 있습니다.
- 클립 자르기, 합치기, 9:16 내보내기

## 설치

[Releases](../../releases/latest)에서 `ClipperSetup.exe`를 받으면 됩니다. 서명이 없어서 SmartScreen 경고가 뜹니다. 관리자 권한은 필요 없습니다.

ffmpeg가 없으면 첫 실행 때 받을 수 있습니다. 오버레이를 쓰려면 WebView2 런타임이 있어야 합니다 (Windows 11은 기본 포함).

## 빌드

.NET 10 SDK가 필요합니다.

```powershell
dotnet build Clipper\Clipper.csproj -c Release
```

설치 파일은 `make-installer.ps1`로 만듭니다.

---

Riot Games와 무관한 개인 프로젝트입니다. 화면만 녹화하며 게임 프로세스나 메모리는 건드리지 않습니다.
