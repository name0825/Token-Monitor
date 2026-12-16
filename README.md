<img src="src/TokenMonitor.App/Assets/token-monitor.png" alt="" width="64" height="64" />

# Token Monitor

Claude Code, Codex, Antigravity의 사용량 한도(5시간 윈도우·주간 윈도우)를 **사용률(%)** 과 **리셋까지 남은 시간**으로 보여주는 Windows 데스크톱 오버레이입니다.

- 지원 OS: Windows 10/11 (x64)
- 기술 스택: C# / .NET 10, WPF, [H.NotifyIcon.Wpf](https://github.com/HavenDV/H.NotifyIcon)

## 화면 구성

툴별로 한 줄씩 표시합니다.

```
[툴 이름]  [5시간 미니바  %  남은 시간]  [주간 미니바  %  남은 시간]  [출처 · 신선도]
```

- 미니바 색상: 60% 미만 녹색 / 60~85% 주황 / 85% 초과 빨강
- 출처: `API` / `로그` / `CLI` 중 어디서 가져온 값인지 표시
- 신선도: 값을 관측한 뒤 경과 시간(`방금`, `n분 전`, `n시간 전`, `n일 전`)
- 조회에 실패하면 해당 툴 아래에 오류 줄이 표시됩니다 (예: `자격 증명 없음`, `CLI 폴백 실패: …`)

## 주요 기능

- 테두리 없는 반투명 오버레이, 항상 위 표시
- Alt+Tab 목록에 나타나지 않음
- 클릭 통과 모드 — 켜면 오버레이 뒤의 창을 그대로 조작할 수 있고, 끄면 드래그로 위치를 옮길 수 있음
- Alt+F4로는 닫히지 않음 (종료는 트레이 메뉴에서)
- Per-Monitor V2 DPI 인식, 저장된 위치가 화면 밖이면 작업 영역 안으로 보정
- 단일 인스턴스 실행 (두 번째 실행은 즉시 종료)

## 트레이 메뉴

| 항목 | 설명 |
|---|---|
| 지금 새로고침 | 즉시 다시 조회 (CLI 폴백 간격 제한도 이번 한 번은 무시) |
| 업데이트 주기 | 3초 / 5초 / 10초 / 15초 / 30초 / 1분 / **3분(기본)** / 5분 / 10분 / 15분 / 30분 |
| 클릭 통과 | 클릭 통과 모드 켜기/끄기 |
| 항상 위 | 다른 창 위에 고정 |
| Claude 표시 / Codex 표시 / Antigravity 표시 | 툴별 줄 표시 여부 |
| Windows 시작 시 실행 | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`에 `TokenMonitor` 값 등록/해제 |
| 종료 | 설정을 저장하고 종료 |

별도 설정 창은 없습니다. 모든 설정은 트레이 메뉴에서 바꿉니다.

## 데이터 소스

공식 값을 직접 읽는 방식을 먼저 쓰고, 실패하면 CLI 화면을 스크래핑하는 방식으로 폴백합니다.

| 툴 | 기본 경로 | 폴백 |
|---|---|---|
| Claude Code | `%USERPROFILE%\.claude\.credentials.json`의 토큰으로 `https://api.anthropic.com/api/oauth/usage` 조회 | `claude` 실행 → `/usage` 화면 파싱 |
| Codex | `%USERPROFILE%\.codex\sessions\YYYY\MM\DD\rollout-*.jsonl` 로그 파싱 | `codex` 실행 → `/status` 화면 파싱 |
| Antigravity | `agy usage --json` CLI JSON 파싱 (`AGY Gem` / `AGY 3P`) | — |

- Codex 로그는 로컬에서 대화가 오갈 때만 갱신되므로, 최신 값이 10분보다 오래되면 CLI 폴백으로 더 최신 값을 확인합니다. 세션 폴더 변경도 감시해 바로 새로고침합니다.
- CLI 폴백은 ConPTY로 CLI를 띄우고 가상 터미널 화면을 재구성한 뒤 파싱합니다. 실행 빈도는 업데이트 주기와 관계없이 **성공 후 최소 10분, 실패 후 최소 2분** 간격으로 제한됩니다.
- Claude API가 요청 제한(429)을 반환하면 최소 60초부터 간격을 두 배씩 늘려 재시도합니다. 짧은 업데이트 주기를 고르면 429에 걸리기 쉽습니다.
- 최신 Claude Code 버전은 로그인 상태에서도 `.credentials.json`의 토큰을 비워 두는 경우가 있습니다. 이때는 CLI 폴백으로만 갱신됩니다.

> Claude usage API, Codex 로그, CLI 화면 형식은 모두 비공식 포맷이라 CLI 업데이트에 따라 바뀔 수 있습니다.

## CLI 폴백 준비

CLI 폴백은 `%LOCALAPPDATA%\TokenMonitor\cli-workdir` 폴더에서 CLI를 실행합니다.

1. 이 폴더에서 `claude`를 한 번 직접 실행해 폴더 신뢰(trust) 프롬프트를 승인합니다.
2. `codex`도 최신 버전으로 업데이트해 둡니다.

업데이트 안내·로그인·trust 프롬프트가 뜨면 폴백은 아무 조작도 하지 않고 `CLI 폴백 설정 필요: …` 실패를 반환합니다.

안전을 위해 작업 폴더 안에 `CLAUDE.md`·`AGENTS.md`·`.claude`·`.codex`·`.mcp.json` 등이 있거나, 상위 폴더에 `CLAUDE.md`·`AGENTS.md`·`.git`이 있으면 CLI를 실행하지 않습니다.

## 개인정보·보안

- `~/.claude`, `~/.codex`는 읽기 전용으로만 접근하며, 토큰 갱신이나 파일 수정을 하지 않습니다.
- 토큰을 저장하거나 로그·화면에 남기지 않습니다. 오류 화면 힌트에서도 계정 정보와 토큰형 문자열은 가립니다.
- 네트워크 요청은 `api.anthropic.com`으로만 나갑니다. 텔레메트리는 없습니다.
- CLI 자식 프로세스는 Job Object로 묶여 앱 종료 시 함께 정리됩니다.

## 설치

[Releases](https://github.com/name0825/Token-Monitor/releases)에서 `TokenMonitor.exe`를 내려받아 실행합니다. self-contained 단일 파일이라 .NET을 따로 설치할 필요가 없습니다.

## 설정 파일

`%APPDATA%\TokenMonitor\settings.json`

| 키 | 기본값 | 설명 |
|---|---|---|
| `Left`, `Top` | 없음 | 오버레이 위치 (DIP) |
| `ClickThrough` | `false` | 클릭 통과 |
| `AlwaysOnTop` | `true` | 항상 위 |
| `Opacity` | `0.85` | 패널 배경 불투명도 (트레이 메뉴에 없음, 파일에서만 변경) |
| `ShowClaude`, `ShowCodex`, `ShowAntigravity` | `true` | 툴별 표시 여부 |
| `PollingIntervalSeconds` | `180` | 업데이트 주기(초) |

## 빌드

요구사항: .NET 10 SDK

```powershell
dotnet build
```

```powershell
dotnet test
```

```powershell
dotnet run --project src/TokenMonitor.App
```

배포용 단일 실행 파일:

```powershell
dotnet publish src/TokenMonitor.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

## 프로젝트 구조

```
TokenMonitor.sln
src/TokenMonitor.App/        WPF 오버레이, 트레이 메뉴, 설정 저장, 자동 시작 (WPF를 참조하는 유일한 프로젝트)
src/TokenMonitor.Core/       UsageSnapshot 모델, IUsageProvider, FallbackUsageProvider, UsagePoller(스케줄링·백오프)
src/TokenMonitor.Providers/  ClaudeOAuthProvider, CodexLogProvider, CliScrapeProvider(ConPTY + TerminalScreen), AntigravityCliProvider
tests/TokenMonitor.Tests/    xUnit 테스트 (픽스처는 Fixtures/ 하위, 네트워크·실제 사용자 폴더 접근 없음)
```
