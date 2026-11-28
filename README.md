# Clipper

Windows용 Valorant 클립 녹화 프로그램입니다. 화면을 계속 녹화하다가 단축키를 누르거나 킬·데스가 감지되면 직전 장면을 MP4로 저장합니다. Overwolf 없이 혼자 동작합니다.

- 직전 15~120초를 저장하는 리플레이 버퍼 (NVENC / AMF / QSV / x264)
- Valorant 킬·데스 자동 클립, 게임 종료 시 킬 클립 합치기
- 오버레이 레이어: 웹 주소(OBS 브라우저 소스), 이미지·GIF·영상 파일, 텍스트
  - 자르기, 회전·반전·기울기, 둥근 모서리·테두리·그림자, 등장·퇴장 움직임
  - 킬·데스·연속 킬 직후에만 표시
  - 녹화에 바로 합성하거나, 따로 녹화해 두었다가 나중에 위치를 바꿔 합성
- 클립 자르기, 합치기, 세로(9:16) 내보내기

## 설치

[릴리스](../../releases/latest)에서 `ClipperSetup.exe`를 받아 실행합니다. 사용자 폴더에 설치되며 관리자 권한이 필요 없습니다. 서명되지 않은 파일이라 Windows SmartScreen 경고가 뜰 수 있습니다.

- ffmpeg가 없으면 Clipper 창에서 "자동으로 받기"를 누르면 됩니다.
- 오버레이 레이어에는 WebView2 런타임이 필요합니다 (Windows 11에는 기본으로 들어 있습니다).
- 새 버전이 나오면 Clipper 창에 알림이 뜹니다.

## 직접 빌드

.NET 10 SDK가 필요합니다.

```powershell
dotnet build Clipper\Clipper.csproj -c Release
```

설치 파일은 `make-installer.ps1`로 만듭니다.

## 알림

Riot Games와 관련이 없는 개인 프로젝트입니다. 게임 화면만 녹화·분석하며 게임 프로세스나 메모리에는 손대지 않습니다.
