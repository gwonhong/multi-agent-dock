# AgentDock

Claude Desktop을 **워크스페이스마다 격리된 3P(써드파티 추론) 인스턴스**로 여러 개 동시에 띄우는 Windows 앱입니다. 써드파티 프로바이더(GLM, Kimi, 사내 게이트웨이 등)는 로컬 게이트웨이의 **모델 맵핑**(haiku/sonnet/opus → 업스트림 모델)으로 연결합니다. 공식 구독(1P) Desktop은 지금처럼 그대로 쓰고, 이 앱이 띄우는 인스턴스는 모두 3P입니다.

- 워크스페이스를 만들면 바탕화면·시작 메뉴에 전용 아이콘의 바로가기가 생깁니다.
- 바로가기(`AgentDock.exe launch --id <id>`)는 워크스페이스 폴더를 준비하고, 게이트웨이를 띄우고, Desktop을 실행합니다.
- AgentDock 앱은 Windows 로그인 때 알림 영역(트레이)에서 시작하고 계속 실행됩니다. 창의 닫기 버튼은 창만 숨깁니다. 트레이 아이콘을 더블클릭하면 창을 열고, 오른쪽 클릭하면 게이트웨이 상태(포트, 실행 중인 워크스페이스 수), 로그 폴더 열기, 게이트웨이 시작·종료, AgentDock 종료 메뉴가 나옵니다. "AgentDock 종료"는 실행 중인 워크스페이스 Desktop도 함께 닫습니다(Windows 로그아웃 때처럼 종료를 요청하고, 5초 안에 꺼지지 않으면 강제 종료). 업데이트 설치 때의 종료는 워크스페이스를 건드리지 않습니다.
- 워크스페이스 Desktop이 실행 중이면 트레이에 **워크스페이스마다 아이콘이 하나씩** 더 생깁니다(워크스페이스 아이콘, 툴팁은 워크스페이스 이름). 더블클릭하면 그 Desktop 창을 앞으로 가져오고, 오른쪽 클릭하면 창 보기·워크스페이스 편집과 위 메뉴가 나옵니다. Desktop을 끄면 아이콘도 사라집니다. 그 워크스페이스 Desktop 자체의 Claude 트레이 아이콘은 AgentDock이 치워 두므로(내 Claude의 트레이 아이콘은 그대로), Windows 작업 표시줄 설정에서 Claude 아이콘을 숨길 필요가 없습니다. 단, Claude Desktop 설정에서 트레이를 끄면 Desktop은 창을 닫을 때 앱을 종료하니 트레이는 켜 두세요.
- 워크스페이스 Desktop의 Code 탭은 **워크스페이스 색으로 물듭니다**(강조색은 아이콘 색, 배경·글자는 그 색 쪽으로 살짝). 실행할 때마다 워크스페이스 전용 Claude Code mod를 `~/.agent-dock\workspaces\<id>\mods\agentdock-theme\`에 쓰고 `CLAUDE_CODE_PLUGIN_DIRS`로 넘깁니다. Chat·Cowork 화면, 작업 표시줄, 창 아이콘은 바뀌지 않습니다.
- 설계와 실측 근거는 [PLAN.md](PLAN.md)에 있습니다.

## 설치

### 설치 파일 (권장)

`AgentDock-Setup-<버전>.exe`를 실행합니다.

- **관리자 권한이 필요 없습니다.** `%LOCALAPPDATA%\Programs\AgentDock`에 사용자별로 설치합니다.
- .NET과 Windows App SDK가 포함돼 있어 따로 설치할 것이 없습니다.
- 시작 메뉴에 `AgentDock`, "설치된 앱"(앱 및 기능)에 제거 항목이 생깁니다.
- 다시 실행하면 업데이트합니다. 설치 위치가 고정이라 기존 워크스페이스 바로가기는 그대로 동작합니다.
- 조용히 설치: `AgentDock-Setup-<버전>.exe /quiet` (종료 코드 0 설치됨, 1 실패, 3 설치 폴더가 계속 사용 중)
- 업데이트할 때 설치 폴더의 파일이 사용 중이면 잠시 기다렸다 다시 시도하고, 폴더를 통째로 바꿀 수 없으면 파일을 하나씩 바꿉니다. 그래도 안 되면 사용 중인 프로그램을 알려 주고 기존 버전을 그대로 둡니다. 기록은 `%TEMP%\AgentDock-Setup.log`에 남습니다.
- 코드 서명이 없어서 처음 실행할 때 SmartScreen 경고가 뜰 수 있습니다("추가 정보" → "실행").

### 제거

"설정 → 앱 → 설치된 앱"에서 AgentDock을 제거하거나 `AgentDock.exe uninstall`을 실행합니다(`--quiet` 가능).
워크스페이스 데이터(`~/.agent-dock`)와 워크스페이스 바로가기는 남겨 두므로, 다시 설치하면 그대로 이어서 쓸 수 있습니다.

### 소스에서 빌드

필요: .NET SDK 10, Windows 10 19041 이상(x64).

```powershell
# 설치 파일 만들기 → artifacts\AgentDock-Setup-<버전>.exe
.\scripts\build-installer.ps1

# 개발 중: 이 PC에 바로 설치 / 제거
.\scripts\install.ps1
.\scripts\uninstall.ps1

# 테스트
dotnet test tests/AgentDock.Tests
```

#### 설치하지 않고 dev 빌드로 앱 실행

```powershell
dotnet build AgentDock.slnx
& .\src\AgentDock.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\AgentDock.App.exe
```

- 앱은 사용자당 하나만 실행됩니다. 설치본이 트레이에서 실행 중이면 dev 빌드는 그 창을 띄우고 바로 종료되므로, 먼저 트레이 메뉴의 "AgentDock 종료"로 설치본을 끄세요. 실행 중인 dev 빌드도 같은 방법으로 꺼야 다시 빌드할 수 있습니다(exe가 잠김).
- `--background`를 붙이면 로그인 시처럼 창 없이 트레이로만 시작합니다.
- dev 빌드의 설정 페이지에서 "Windows 로그인 시 시작"을 켜면 dev exe 경로가 등록됩니다. 설치본으로 되돌리려면 설치본에서 다시 켜거나 재설치하세요.
- 데이터(`~/.agent-dock`)는 설치본과 같이 씁니다. 따로 쓰려면 실행 전에 `$env:AGENTDOCK_HOME`을 다른 폴더로 지정하세요.

버전은 `Directory.Build.props`의 `<Version>`을 따릅니다.

## 대화 기록은 어디에 저장되고, 무엇이 공유되나

워크스페이스는 **기본 Desktop과 서로 다른 앱처럼** 동작합니다. 대화가 공유된다고 기대하기 쉬운 부분이라 정리해 둡니다.

| 종류 | 저장 위치 | 공식 구독 Desktop과 공유 | 워크스페이스끼리 공유 |
|---|---|---|---|
| Chat / Cowork 대화 | 1P: Anthropic 서버(계정). 3P: 워크스페이스 폴더 `local\Claude-3p\` | ❌ | ❌ |
| Desktop 사이드바의 Code 세션 목록 | 워크스페이스 폴더 `local\Claude-3p\claude-code-sessions\` | ❌ | ❌ |
| Code 탭 대화 본문·메모리·설정 | `.claude` 폴더 (아래 `.claude 격리` 설정에 따라 다름) | 격리하지 않으면 같은 폴더 | 격리하지 않으면 같은 폴더 |

- 공식 구독의 Chat 대화는 계정에 묶여 서버에 저장됩니다. 3P 워크스페이스는 로그인 없이 게이트웨이로만 연결하므로 그 대화를 불러올 수 없습니다.
- 3P의 Chat·Cowork 대화와 사이드바 목록은 Desktop이 인스턴스의 userData에만 저장하므로 `.claude` 설정과 관계없이 워크스페이스마다 따로입니다.
- 결국 **앱 화면에서 보이는 세션 공유는 없습니다.** `.claude`를 격리하지 않으면 공유되는 것은 Code 탭의 대화 파일·메모리·설정·플러그인이고, 대화는 CLI `claude --resume`으로만 이어볼 수 있습니다.
- 사이드바 목록까지 공유하려면 Desktop 내부 구조(`ant-did`)를 맞추고 폴더를 정션으로 묶어야 합니다. 실험으로 가능함은 확인했지만(PLAN.md R14·R19) 기본 동작에서 벗어나고 Desktop 업데이트에 약해서 넣지 않았습니다.

## 고급 설정: `.claude` 격리

워크스페이스 편집 화면의 **고급 설정**에 있습니다. Code 탭이 쓰는 `.claude` 폴더(대화 기록·메모리·`settings.json`·`.claude.json`·플러그인)를 워크스페이스 전용으로 둘지 정합니다. **대부분은 기본값 그대로 두면 됩니다.**

| 설정 | `.claude` 위치 | 대화 기록·메모리·설정 | 플러그인·스킬·명령 등 |
|---|---|---|---|
| 격리 안 함 (`~/.claude` 그대로) | `~/.claude` | 기본 Desktop·CLI와 공유 | 공유 |
| **`.claude` 격리, 플러그인·스킬은 공유 (기본)** | 워크스페이스 `claude\` | 워크스페이스 전용 | `~/.claude`와 공유 (정션) |
| `.claude` 완전 격리 | 워크스페이스 `claude\` | 워크스페이스 전용 | 워크스페이스 전용 |

### 격리하면 얻는 것

1. **대화 기록과 메모리 분리.** `projects\`(대화 본문, 프로젝트별 메모리)와 `history.jsonl`(프롬프트 기록)이 워크스페이스 폴더에만 쌓입니다. 회사 게이트웨이로 나눈 대화가 개인 구독 쪽 `~/.claude`와 섞이지 않습니다.
2. **설정 오염 방지.** `~/.claude\settings.json`의 `env`, 권한, 훅 등이 들어오지 않습니다. 예를 들어 다른 도구가 그곳에 `ANTHROPIC_*`를 써 두어도 영향이 없습니다. (격리하지 않을 때는 런처가 모델 관련 env를 항상 덮어써서 막습니다.)
3. **`.claude.json` 분리.** 신뢰한 프로젝트, 사용자 MCP 서버, 온보딩 상태를 워크스페이스마다 따로 가집니다.
4. **깔끔한 삭제.** 워크스페이스를 지우면 그 Code 탭 대화 기록도 함께 지워집니다.

### 언제 무엇을 고르나

- **회사 업무용, 다른 프로바이더용** → 기본값(`.claude` 격리, 플러그인·스킬은 공유). 기록은 분리하고 플러그인은 한 곳에서 관리합니다.
- **기록·설정이 섞여도 괜찮고 CLI로 대화를 이어보고 싶을 때** → 격리 안 함.
- **플러그인까지 완전히 다르게 쓰고 싶을 때** → 완전 격리.

참고:
- 기본값에서는 실행할 때마다 `~/.claude\settings.json`의 `enabledPlugins`·`extraKnownMarketplaces` 중 **워크스페이스에 아직 없는 항목만** 워크스페이스 `settings.json`에 추가합니다. 워크스페이스에서 끄거나 켠 플러그인은 그 상태가 유지되고, `~/.claude`에서 새로 켠 플러그인은 처음 한 번 따라옵니다. 워크스페이스 쪽 변경은 `~/.claude`로 돌아가지 않습니다.
- 기본값에서 워크스페이스가 플러그인을 설치·삭제하면 `~/.claude\plugins`가 바뀌어 기본 Desktop에도 반영됩니다. 공유 플러그인은 기본 Desktop에서 관리하는 것을 권장합니다.
- `settings.json` 초기값(1회 복사 / 새로 시작)과 `CLAUDE.md`(참조 / 1회 복사 / 없음)도 같은 고급 설정에서 고릅니다. 참조는 워크스페이스 `CLAUDE.md`에 `@~/.claude/CLAUDE.md` 한 줄을 두는 방식입니다.

## 데이터 위치

| 경로 | 내용 |
|---|---|
| `%LOCALAPPDATA%\Programs\AgentDock` | 프로그램 (설치 파일이 관리) |
| `~/.agent-dock\agentdock.db` | 프로바이더, 워크스페이스, 맵핑 (API 키는 DPAPI로 암호화) |
| `~/.agent-dock\workspaces\<id>\local\Claude-3p\` | 워크스페이스 Desktop userData: Chat·Cowork 대화, Code 세션 목록, 3P 설정 |
| `~/.agent-dock\workspaces\<id>\claude\` | 격리한 워크스페이스의 `.claude` |
| `~/.agent-dock\workspaces\<id>\mods\agentdock-theme\` | Code 탭 색 mod (실행할 때마다 다시 씀, 직접 고치지 말 것) |
| `~/.agent-dock\logs\` | 런처·게이트웨이 로그 |
| `%LOCALAPPDATA%\Claude-3p\vm_bundles` | Cowork VM 이미지. 모든 워크스페이스가 정션으로 함께 씁니다 |
