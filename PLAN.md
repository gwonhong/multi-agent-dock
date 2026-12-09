# AgentDock (가칭) — Claude Desktop 3P 다중 인스턴스 런처 + 모델 맵핑 게이트웨이

> 목표: Claude Desktop을 **워크스페이스 단위로 격리된 3P(써드파티 추론) 인스턴스**로 여러 개 동시에 띄운다. 써드파티 프로바이더는 **로컬 게이트웨이의 모델 맵핑**으로 연결한다. WinUI 3 GUI로 워크스페이스를 만들고 `.lnk` 바로가기로 다시 실행한다.
>
> 범위: **Claude만** (Codex는 이후 별도 단계). 이 앱이 띄우는 인스턴스는 **무조건 3P**이고, 공식 구독(1P)은 기존 기본 인스턴스를 그대로 쓴다.
>
> 작성일: 2026-12-01 · 마지막 결정 반영: 2026-12-02 · 기준: Claude Desktop `6.28899.6.0` (MSIX), Claude Code `2.1.330`, CC Switch `v4.0.46`

## 구현 세션 시작 안내
- **확정된 설계**: 1절(아키텍처), 2절(`~/.agent-dock` + SQLite, 실행 흐름, 3P 프로필, 바로가기·아이콘), 3절(맵핑·게이트웨이), 4.2절(`.claude` 세 모드와 플러그인 경로 정규화), 5절(GUI), 6절 Phase 1(범위와 완료 기준). 0·8절은 근거가 된 실측 기록이다.
- **폐기된 안**: 워크스페이스 폴더 자기 완결(`workspace.json`/가져오기), 세션 그룹, `.claude` 조합 ④. 본문에 "채택하지 않음"으로 표시돼 있다.
- **참고 코드**: `spike/mock-gateway/server.mjs`(모의 게이트웨이: `/ws/<id>` 라우팅, 토큰, 맵핑, SSE, `/api/hello`)와 `spike/ws.ps1`(Desktop 3P 실행 절차: `LOCALAPPDATA` 재지정, `Microsoft`·`vm_bundles` 정션, configLibrary 작성, env 주입). `ws.ps1`은 결정 이전 폴더 구조라서 **절차만 참고**한다.
- **이 PC의 현재 상태**: 실제 `%LOCALAPPDATA%\Claude-3p\vm_bundles`에 Cowork VM 이미지(약 8.7GB)가 있다. 앱의 공용 VM 캐시로 그대로 쓰면 된다. `~/.agent-dock`은 아직 없다. 프로젝트 폴더는 git 저장소이고 **공개** 저장소 `github.com/gwonhong/multi-agent-dock`에 올라가 있다(첫 커밋 `b0e0aa9`). 그래서 토큰, API 키, `~/.agent-dock`의 내용, 실험 로그는 커밋하지 않는다. 솔루션을 만들 때 `.gitignore`(`bin/`, `obj/`, `*.user`, `.vs/`, 로컬 설정·로그)부터 추가한다.
- **실험 환경 (2026-12-02 기준, 재사용 가능)**:
  | 대상 | 상태 | 위치·접속 |
  |---|---|---|
  | 모의 게이트웨이 | **꺼져 있음** — 필요하면 구현 세션이 직접 백그라운드로 띄운다(아래 명령) | 설정 `…\scratchpad\p0\gateway\config.json`(워크스페이스 `a`/`b`의 토큰·맵핑, 바꾸면 자동 재로드), 요청 로그 `…\gateway\requests.jsonl` |
  | 워크스페이스 A | Desktop pid 15448, `.claude` 모드 ①(`~/.claude` 그대로) | `…\p0\workspaces\A`, 게이트웨이 `http://127.0.0.1:15731/ws/a`, 토큰 `A\token.txt`, 맵핑 `mock-a-{haiku,sonnet,opus}`(Sonnet 1M) |
  | 워크스페이스 B | Desktop pid 20484, 모드 ②(격리 + plugins·skills 정션) | `…\p0\workspaces\B`, `/ws/b`, 토큰 `B\token.txt`, 맵핑 `mock-b-kimi{-fast,,-thinking}` |
  - `…\scratchpad` = `C:\Users\gwon\AppData\Local\Temp\claude\5efbe7510eacde11\264e77bf-c3f1-4b05-a29b-10ad39a4d272\scratchpad`. 이 폴더는 설계 세션의 임시 폴더라서 **언제든 정리될 수 있다**. 없어졌으면 아래 명령으로 새로 만든다.
  - **모의 게이트웨이 띄우기** (구현 세션에서 백그라운드 작업으로): 작업 폴더를 `…\scratchpad\p0\gateway`로 두고 `node C:\Users\gwon\projects\second-claude-code\spike\mock-gateway\server.mjs config.json`. 띄우면 A·B가 바로 다시 연결된다. 새로 만들 때 config 예시: `{"port":15731,"workspaces":{"a":{"token":"…","routes":{"claude-sonnet-5-5":{"tier":"sonnet","upstream":"x"}}}}}`. 워크스페이스는 `spike/ws.ps1 -Name A -Root <폴더> -GatewayConfig <config.json> -Launch`로 만든다.
  - **A·B는 아직 떠 있지만 모의 게이트웨이가 꺼져 있어서 지금은 연결 오류를 낸다.** 쓰지 않을 거면 종료한다.
  - **포트 충돌**: 실제 게이트웨이의 기본 포트도 15731이다. 모의 게이트웨이와 실제 게이트웨이를 동시에 띄우지 않거나, 한쪽 포트를 바꾼다. A·B의 Desktop 프로필은 15731을 가리킨다.
  - A·B에는 채택하지 않은 세션 그룹 정션(`claude-code-sessions` → `p0\session-group`)이 걸려 있다. 실제 구현에 옮기지 않는다.
  - 정리: `Stop-Process -Id 15448,20484`(Desktop A·B). 실제 `%LOCALAPPDATA%\Claude-3p\vm_bundles`는 지우지 않는다(공용 VM 캐시).
- **주의**: Desktop 내부 동작(F2, F4, R13 등)은 버전에 따라 바뀔 수 있다. 구현 전에 설치된 Desktop 버전이 `6.28899.6.0`과 다르면 0절의 핵심 사실(3P 폴더 계산, 모델명 검증, VM 경로)을 다시 확인한다.

---

## 0. 조사 결과 (실측)

이 PC에서 Desktop 번들(`app.asar`)과 Claude Code 바이너리를 분석했고, 실험 인스턴스를 다섯 번 띄워 확인했다.

| # | 항목 | 결과 |
|---|------|------|
| F1 | `CLAUDE_USER_DATA_DIR` | ❌ 정식 서명 빌드는 **무시한다**. ShellExecute로 실행해도, 환경 블록을 직접 넘겨 실행해도(실험 1·5) 즉시 종료되고 기존 인스턴스로 흡수된다. 코드에도 *"signed builds ignore it"* 로그가 있다. |
| F2 | 3P 데이터 폴더를 정하는 입구 | Desktop 코드에서 3P 폴더(`Claude-3p`)를 계산하는 입력은 `CLAUDE_USER_DATA_DIR`(무시됨)과 **`LOCALAPPDATA`뿐**이다: `b6() = %LOCALAPPDATA%\Claude-3p`. 3P 모드가 켜지면 userData가 이 폴더로 강제되고 `--user-data-dir`도 무시된다. |
| F3 | 환경 변수 전달 | App Execution Alias(`%LOCALAPPDATA%\Microsoft\WindowsApps\claude-desktop.exe`)를 `CreateProcess`(`UseShellExecute=false`)로 실행하면 환경 블록이 MSIX 앱까지 그대로 전달된다. |
| F4 | **워크스페이스별 3P** | ✅ `LOCALAPPDATA=<ws>\local`로 실행하면 `<ws>\local\Claude-3p\`의 설정으로 3P 모드가 독립적으로 켜진다. 로그인 화면을 건너뛴다(`deploymentMode:"3p"` + `disableDeploymentModeChooser`). 기본 인스턴스의 구독은 공유되지 않는다. 게이트웨이 URL의 경로(`/ws/<id>`)도 받아들인다. (실험 4: `[custom-3p] 3P mode active { provider: 'gateway' }`) |
| F5 | 모델명 검증 | gateway 모드의 모델 ID는 `claude`/`opus`/`sonnet`/`haiku`/`fable`을 포함해야 하고, `glm|kimi|qwen|deepseek|gpt|minimax|…` 조각이 들어가면 **목록에서 삭제**된다(`claude-glm-4-6`도 거부됨). → Claude다운 별칭을 실제 모델로 바꿔주는 맵핑이 필수다. |
| F6 | `LOCALAPPDATA` 재지정의 부작용 | ⚠️ alias를 못 찾으면 Desktop이 `HKCU\Software\Classes\Applications\claude-desktop.exe`("연결 프로그램")를 **삭제**한다. `<ws>\local\Microsoft` → 실제 `%LOCALAPPDATA%\Microsoft` **정션**으로 막을 수 있다(실험 4에서 확인). 기본 인스턴스가 시작될 때 다시 만들어진다. |
| F7 | API 키 | Desktop은 프로필의 `inferenceGatewayApiKey`를 DPAPI로 봉인하면서 파일을 다시 쓴다. → 실제 키는 게이트웨이에만 두고, Desktop에는 워크스페이스 로컬 토큰만 준다. |
| F8 | `.claude` 위치 | Desktop과 Claude Code 모두 `CLAUDE_CONFIG_DIR`을 따른다. 없으면 `~/.claude`를 쓴다. 자식 Claude Code 프로세스는 환경을 상속한다. |
| F9 | 플러그인 폴더 | Claude Code: `CLAUDE_CODE_PLUGIN_CACHE_DIR`이 있으면 `<config>\plugins`를 **통째로 대체**한다(marketplaces, installed_plugins.json, cache 전부). **Desktop**: 플러그인 UI가 항상 `<CLAUDE_CONFIG_DIR>\plugins`를 읽고 이 변수를 **무시**한다. → 공유하려면 **환경 변수 + 정션**을 둘 다 걸어야 두 쪽이 같은 폴더를 본다. |
| F10 | `.claude` 하위의 사용자 리소스 | Desktop이 다루는 사용자 단위 폴더: `skills`, `commands`, `agents`, `hooks`, `workflows`, `routines`, `output-styles`. 파일: `settings.json`, `CLAUDE.md`. 세션 계열: `projects`(대화 기록·메모리), `sessions`, `todos`, `file-history`, `shell-snapshots`. |
| F11 | Desktop userData 안의 Code 상태 | `<ws>\local\Claude-3p\`에 `claude-code\`(Claude Code 바이너리)와 `claude-code-sessions\`(Code 탭 세션 목록), `git-worktrees.json`이 생긴다. → `~/.claude`를 공유해도 **사이드바 세션 목록은 인스턴스별**일 수 있다(대화 기록 파일 자체는 공유). Phase 0에서 확인한다. |
| F12 | CC Switch | MIT 라이선스. 모델 맵핑(`proxy/model_mapper.rs`), Desktop 3P 프로필(`claude_desktop_config.rs`), Anthropic↔OpenAI 변환(`proxy/providers/transform.rs`, `streaming*.rs`)을 포팅한다. CC Switch의 라우터는 앱 종류별 "현재 프로바이더" 하나뿐이라 동시 다중 프로바이더가 안 된다. → 라우팅은 워크스페이스별로 새로 만든다. |

### 0.1 검토한 다른 방법 (왜 `LOCALAPPDATA`인가)
| 방법 | 사례 | 3P 다중 인스턴스 | 판정 |
|---|---|---|---|
| `--user-data-dir` | [Markwork51020/claude-desktop-multi-account](https://github.com/Markwork51020/claude-desktop-multi-account), [vodongha/claude-desktop-clone](https://github.com/vodongha/claude-desktop-clone), [Zoltak-Dev/ai-multi-instance](https://github.com/Zoltak-Dev/ai-multi-instance) 등 대부분 | ❌ 3P 모드가 켜지면 무시된다 | 공식 계정 다중 로그인용 |
| `CLAUDE_USER_DATA_DIR` (MSIX 그대로) | — | ❌ 서명 빌드는 무시(실험 1·5) | 불가 |
| 앱을 패키지 밖으로 복사 + `CLAUDE_USER_DATA_DIR` | [fizzexual/MultiAIccount](https://github.com/fizzexual/MultiAIccount) | ❌ 6.28899에서는 복사본도 무시하고 `%APPDATA%\Claude`를 썼다(실험 6). 게다가 `HKCU\Software\Classes\claude`(`claude://` 처리기)를 복사본 exe로 **가로챘다**(되돌림 완료). 샌드박스 해제와 자동 업데이트 상실 문제도 있다 | 불가 + 위험 |
| configLibrary 프로필 전환 | CC Switch, [BeiZi6/claude-3p-setup](https://github.com/BeiZi6/claude-3p-setup) | ❌ 한 번에 하나 | 전환일 뿐 |
| 공식 문서 | [3P data storage](https://claude.com/docs/third-party/claude-desktop/data-storage) | 경로는 `%LOCALAPPDATA%\Claude-3p\`로 고정. 재지정 방법은 안내하지 않음 | — |
| 별도 Windows 사용자 계정(`runas`) / VM | — | ⭕ 원리상 가능 | 너무 무거움 |
| **`LOCALAPPDATA` 재지정** | (이 계획) | ⭕ 실험 4 성공 | **채택**. 문서화된 경로(`%LOCALAPPDATA%\Claude-3p`)를 그대로 쓰되, 프로세스가 보는 `%LOCALAPPDATA%`만 바꾸는 방식이라 앱을 건드리지 않는다 |

---

## 1. 아키텍처 — CC Switch 방식: 앱이 전부 관리한다

```
AgentDock.App (WinUI 3) ──읽기/쓰기──▶ ~/.agent-dock\agentdock.db (SQLite: 프로바이더, 워크스페이스, 맵핑, 격리 옵션, 비밀 값)
        │ .lnk 생성                          ▲
        ▼                                    │ 읽기 (WAL)
.lnk → AgentDock.exe launch --id <wsId> ─────┤
        1) DB에서 워크스페이스 설정을 읽는다
        2) 게이트웨이가 없으면 띄운다 (단일 인스턴스)
        3) ~/.agent-dock\workspaces\<id>\ 준비: 폴더, 정션, `.claude` 모드, 3P 프로필 재작성, 플러그인 경로 정규화
        4) 환경 블록과 함께 claude-desktop.exe 실행
                     │
   Desktop #A(GLM)   Desktop #B(Kimi)   Desktop #C(OpenRouter)      ← 기본 인스턴스(공식 구독)는 별개로 그대로
        └──────── http://127.0.0.1:15731/ws/<wsId>/v1/messages ────────┘
                                   ▼
                AgentDock.Gateway (Kestrel, 백그라운드)
                 - 워크스페이스 토큰 인증
                 - haiku/sonnet/opus 별칭 → 업스트림 모델 맵핑, 1M 처리
                 - 프로토콜 변환 (Anthropic / OpenAI Chat / OpenAI Responses)
                 - 설정과 API 키는 DB에서 읽는다 (앱이 바꾸면 named pipe로 알림 → 즉시 반영)
```

| 프로젝트 | 종류 | 역할 |
|---|---|---|
| `AgentDock.Core` | Class Library | SQLite 접근(`Microsoft.Data.Sqlite`)과 마이그레이션, 도메인 모델, 워크스페이스 준비기(폴더·정션·`.claude` 모드·3P 프로필·경로 정규화), 런처, `.lnk`(IShellLinkW COM), DPAPI |
| `AgentDock.Gateway` | ASP.NET Core 라이브러리 | 라우팅, 맵핑, 프로토콜 변환, SSE 스트리밍 변환 |
| `AgentDock` | WinExe (창 없음) | `launch --id` / `serve` / `stop`. `.lnk`의 대상이며 게이트웨이를 호스팅한다(named mutex로 단일 인스턴스). |
| `AgentDock.App` | WinUI 3, Windows App SDK, **unpackaged**, self-contained | GUI. 사용자별 고정 경로(`%LOCALAPPDATA%\Programs\AgentDock\`)에 설치한다. 다시 설치해도 경로가 같아서 기존 `.lnk`가 그대로 동작한다. |
| `AgentDock.Tests` | xUnit | 맵핑·변환 골든 테스트, DB 마이그레이션, 준비기(정션·병합·정규화) 테스트 |

.NET 10 (이 PC에 SDK 10.0.404 설치됨).

---

## 2. 데이터 저장소와 워크스페이스

### 2.0 결정 (2026-12-02)
- **앱이 모든 것을 관리한다.** 설정은 SQLite DB 하나에, 워크스페이스 데이터 폴더는 앱이 정한 위치에 둔다. CC Switch(`~/.cc-switch\cc-switch.db`)와 같은 방식이다.
- **루트는 `~/.agent-dock\` 하나다.** 앱 설치 폴더가 아니라서 앱을 제거해도 지워지지 않는다. 다시 설치하면 가져오기 없이 그대로 이어진다.
- 앞서 검토한 "워크스페이스 폴더 자기 완결(`workspace.json`, 가져오기, 상대 경로)"은 **폐기**했다. 맵퍼 의존성을 어차피 없앨 수 없는데 구조만 복잡해졌기 때문이다.
- 워크스페이스 폴더는 앱만 만들고 옮긴다. 그래서 폴더 이동으로 생기던 문제(`.lnk` 깨짐, Cowork 세션의 절대 경로)가 사라진다.

### 2.1 폴더 구조
```
~/.agent-dock\
  agentdock.db (+ -wal, -shm)    SQLite. 설정의 유일한 원본
  workspaces\<id>\               이하 <ws>. id는 짧은 무작위 문자열(경로를 짧게 유지)
    local\                       실행 시 LOCALAPPDATA로 지정
      Microsoft\  ⇒              정션 → 실제 %LOCALAPPDATA%\Microsoft (F6)
      Claude-3p\                 Desktop userData: Cowork 세션, Code 세션 목록, Desktop 설정·MCP
        configLibrary\           3P 프로필 (실행마다 DB 기준으로 재작성)
        vm_bundles\  ⇒           정션 → 실제 %LOCALAPPDATA%\Claude-3p\vm_bundles (VM 서비스 제약상 강제 공유, R13)
        claude-code\ 등          캐시 (지워도 Desktop이 다시 받음)
    claude\                      CLAUDE_CONFIG_DIR (세션 격리일 때, 4.2)
      plugins\, skills\ … ⇒      확장 공유일 때 정션 → ~/.claude\…
    git\                         (선택) gitconfig, gh 로그인
    tmp\                         (선택) CLAUDE_CODE_TMPDIR
  icons\<id>.ico                 워크스페이스 아이콘 (바로가기, 앱 목록)
  logs\                          런처·게이트웨이 로그
  backups\                       DB 마이그레이션 전 자동 백업
```
- 워크스페이스 표시 이름은 DB에만 있다. 이름을 바꿔도 폴더는 그대로다.

### 2.2 DB 스키마 (v1 초안)
| 테이블 | 주요 열 |
|---|---|
| `providers` | id, name, preset_key, protocol(`anthropic`/`openai-chat`/`openai-responses`), base_url, auth_scheme(`bearer`/`x-api-key`), extra_headers_json, **api_key (DPAPI BLOB)**, created_at, updated_at |
| `workspaces` | id, name, icon, provider_id → providers, claude_mode(`user`/`isolated`/`isolated-all`, 4.2), settings_seed, claude_md_mode, git_identity_json, env_json, egress_hosts_json, **gateway_token (DPAPI BLOB)**, sort_order, pinned, created_at, last_launched_at |
| `mappings` | workspace_id, tier(`haiku`/`sonnet`/`opus`), alias(예: `claude-sonnet-5-5`), upstream_model, supports_1m — 기본 키 (workspace_id, tier) |
| `custom_models` (v2) | workspace_id, alias(반드시 `claude-`로 시작), upstream_model(비면 Sonnet 슬롯), supports_1m, sort_order — 기본 키 (workspace_id, alias). 세 티어 외 사용자 정의 모델. 별칭 정확히 일치로만 해석되고 Desktop 모델 목록에는 티어 뒤에 붙는다 |
| `app_settings` | key, value (게이트웨이 포트, UI 설정 등) |
- 스키마 버전은 `PRAGMA user_version`으로 관리한다. 마이그레이션 전에 `backups\`로 DB를 복사한다.
- **프로바이더는 여러 워크스페이스가 같이 쓸 수 있다.** API 키를 바꾸면 한 번에 모두 적용된다. 프리셋을 고르면 프리셋 값으로 `providers` 행을 하나 만든다.
- 실행 중 상태(어떤 워크스페이스가 어느 pid로 떠 있는지)는 DB에 쓰지 않고 게이트웨이 프로세스 메모리에 둔다.

### 2.3 실행 흐름 (`AgentDock.exe launch --id <id>`)
1. DB에서 워크스페이스·프로바이더·맵핑을 읽는다.
2. 게이트웨이가 없으면 띄우고, named pipe로 "워크스페이스 <id> 실행"을 알린다.
3. `<ws>`를 준비한다. 폴더를 만들고, `Microsoft`·`vm_bundles` 정션을 걸고, `.claude` 모드(정션, `settings.json` 키 병합)를 적용한다. 3P 프로필을 재작성하고 플러그인 경로를 정규화한다. 모두 멱등 동작이라 매 실행마다 해도 된다.
4. 환경 블록(`LOCALAPPDATA`, `CLAUDE_CONFIG_DIR`, 모델 env 등)과 함께 Desktop을 실행한다.
5. 같은 워크스페이스가 이미 떠 있으면 새로 띄우지 않는다. Desktop이 자기 단일 인스턴스 잠금으로 기존 창을 앞으로 가져온다.

### 2.4 비밀 값
- API 키와 게이트웨이 토큰은 DB의 BLOB 열에 **DPAPI(CurrentUser)**로 암호화해 넣는다. 같은 PC, 같은 Windows 사용자라면 앱을 다시 설치해도 그대로 풀린다.
- 다른 PC나 다른 사용자, Windows를 새로 설치한 경우에는 풀리지 않는다. 이때는 나머지 설정은 그대로 두고 **API 키만 다시 입력**받는다.
- 게이트웨이 토큰은 Desktop 프로필에 매 실행 평문으로 들어가고, Desktop이 이를 다시 DPAPI로 봉인한다(F7).

### 2.5 세션 그룹은 만들지 않는다 (결정 2026-12-02)
- Phase 0에서 `ant-did` 복사 + `claude-code-sessions` 정션으로 인스턴스끼리 Code 세션 목록을 공유할 수 있음을 확인했다(R14, R19). 하지만 복잡도에 비해 이득이 작아서 **채택하지 않는다**.
- 각 워크스페이스의 Desktop 사이드바(Code 세션 목록)는 항상 그 워크스페이스 것만 보여준다. `.claude`를 `~/.claude`로 쓰는 모드(4.2의 ①)에서는 대화 본문이 `~/.claude\projects`에 쌓이므로 CLI `claude --resume`으로는 서로 이어볼 수 있다.

### 2.6 3P 설정 작성 (실행할 때마다 DB 기준으로 다시 씀 — F7)
`local\Claude-3p\claude_desktop_config.json` → `{ "deploymentMode": "3p" }` (기존 키는 병합해서 보존)

`local\Claude-3p\configLibrary\_meta.json` → `{ "appliedId": "<고정 uuid>", "entries": [{ "id": "<고정 uuid>", "name": "AgentDock" }] }`

`local\Claude-3p\configLibrary\<uuid>.json`
```json
{
  "inferenceProvider": "gateway",
  "inferenceGatewayBaseUrl": "http://127.0.0.1:15731/ws/<wsId>",
  "inferenceGatewayApiKey": "<워크스페이스 로컬 토큰>",
  "inferenceGatewayAuthScheme": "bearer",
  "disableDeploymentModeChooser": true,
  "inferenceModels": [
    { "name": "claude-opus-5-5",   "labelOverride": "Opus → glm-4.6",      "supports1m": false },
    { "name": "claude-sonnet-5-5", "labelOverride": "Sonnet → glm-4.6",    "supports1m": true  },
    { "name": "claude-haiku-5-5",  "labelOverride": "Haiku → glm-4.5-air" }
  ],
  "coworkEgressAllowedHosts": ["*"]
}
```
- `coworkEgressAllowedHosts`에 잘못된 형식(예: `$defaults`)이 섞이면 Desktop이 "구성을 확인해야 할 수 있습니다" 배너를 띄운다. 허용 형식은 `*`, `localhost`, `host[:port]`, `*.host[:port]`이다(R20). 새 워크스페이스의 기본값은 `*`(모든 호스트)이고, 워크스페이스 편집 화면에서 좁힐 수 있다.

### 2.7 바로가기
- `IShellLinkW`로 생성한다. Target `%LOCALAPPDATA%\Programs\AgentDock\AgentDock.exe`(고정 설치 경로), Args `launch --id <id>`, 아이콘 `~/.agent-dock\icons\<id>.ico`. 위치는 바탕화면이나 시작 메뉴 `AgentDock\` 폴더.
- **아이콘**: Desktop 창은 모두 같은 "Claude" 제목과 작업 표시줄 그룹으로 보여서(R12, 4.5) 바로가기 아이콘이 거의 유일한 구분 수단이다. 마법사에서 이미지(.ico/.png)를 고르거나, 기본 아이콘에 색·글자 배지를 얹어 만든다. 앱은 이를 `.ico`(16~256px 다중 크기)로 변환해 `icons\<id>.ico`에 저장하고 앱 목록에서도 같은 아이콘을 쓴다. 아이콘을 바꾸면 그 워크스페이스의 `.lnk`를 다시 쓴다.
- 경로가 아니라 **id로 실행**하고, 워크스페이스 폴더는 앱이 옮기지 않는 한 그대로다. 그래서 `.lnk`는 깨지지 않는다. 워크스페이스를 삭제한 뒤 남은 `.lnk`로 실행하면 런처가 "삭제된 워크스페이스" 안내를 띄운다.

### 2.8 백업과 다른 PC로 옮기기
- 백업은 인스턴스를 모두 닫고 `~/.agent-dock\`을 통째로 복사하면 된다. 앱의 [모두 백업]·[내보내기]는 캐시(`claude-code\`, `Cache\` 등)를 뺀 zip을 만든다(구현: `Core/Backup/WorkspaceArchive.cs`).
  - zip: `agentdock-manifest.json`(설정·맵핑·사용하는 프로바이더, **API 키·게이트웨이 토큰 제외**) + `icons\` + `data\<id>\`(선택). 정션은 따라가지 않고, `mods\`·Chromium 캐시·로그·맞춤법 사전·`claude-code(-vm)\`는 뺀다.
  - 데이터 포함 내보내기는 실행 중인 워크스페이스를 거부한다(Desktop이 LevelDB·쿠키 파일을 잠금).
  - 가져오기는 덮어쓰지 않는다. id가 이미 있으면 새 id의 복사본. 프로바이더는 같은 id → 같은 주소·프로토콜 순으로 기존 것을 쓰고, 없으면 키 없이 만든다.
  - 폴더 위치(데이터 루트, id, `~/.claude`)가 바뀌면 `.json`·`.jsonl`의 절대 경로(일반·JSON 이스케이프·`/` 표기)를 새 위치로 바꾼다.
- 다른 PC에서는 DPAPI 때문에 API 키만 다시 입력하면 된다(2.4). Chromium 쿠키도 DPAPI라 풀리지 않지만 3P 워크스페이스는 로그인이 없어 영향이 없다.
- 데이터 루트를 다른 드라이브로 옮기는 기능은 Cowork 세션 기록에 절대 경로가 들어 있어서(실측) 경로 재작성이 필요하다. 우선순위를 낮춰 Phase 3 이후로 둔다.

---

## 3. 모델 맵핑 (UI는 CC Switch 방식)

### 3.1 프로바이더 설정
| 필드 | 값 |
|---|---|
| 프로토콜 | `Anthropic Messages` / `OpenAI Chat Completions` / `OpenAI Responses` |
| Base URL | 예: `https://open.bigmodel.cn/api/anthropic` |
| 인증 | `x-api-key` / `Authorization: Bearer` (+ 추가 헤더) |
| API Key | DB `providers.api_key`에 DPAPI로 저장 (2.4) |
| 프리셋 | 앱에 내장(읽기 전용). 고르면 그 값으로 `providers` 행을 만든다. 한 프로바이더를 여러 워크스페이스가 같이 쓴다 |
| [모델 불러오기] | 업스트림 `/v1/models`를 호출해 드롭다운을 채운다(지원하는 곳만) |
| [연결 테스트] | 최소 요청 1회 |

### 3.2 워크스페이스 맵핑 화면
```
              업스트림 모델             1M
Haiku   →   [ glm-4.5-air      ▼]     [ ]
Sonnet  →   [ glm-4.6          ▼]     [✓]
Opus    →   [ glm-4.6          ▼]     [ ]
(고급) 클라이언트 별칭: claude-haiku-5-5 / claude-sonnet-5-5 / claude-opus-5-5   — 바꿀 수 있지만 Claude-safe 검증을 거친다
```
- 별칭 → 업스트림 해석 순서(CC Switch `map_proxy_request_model` 포팅): ① 별칭 정확히 일치 → ② `[1m]` 제거 후 일치 → ③ 티어 키워드(opus/sonnet/haiku, fable은 opus로) → ④ Sonnet 슬롯 → ⑤ 그래도 없으면 400 오류(엉뚱한 모델로 조용히 보내지 않는다).
- 1M 체크: Desktop에 `supports1m: true`로 알린다. 클라이언트가 붙이는 `[1m]`과 `context-1m` 베타 헤더는 업스트림에 보내기 전에 제거한다.
- 응답의 `model` 필드(비스트리밍 본문, SSE `message_start`)는 클라이언트가 요청한 별칭으로 되돌린다.
- 빈 슬롯은 Sonnet 슬롯 값으로 채운다(CC Switch 폴백 규칙).
- 맵핑 변경은 게이트웨이에 즉시 반영된다. 모델 선택 목록(라벨)은 Desktop을 재시작해야 바뀐다. GUI에 "재시작 필요" 배지를 띄운다.

### 3.3 게이트웨이
- `127.0.0.1:15731`(변경 가능, Chromium 차단 포트는 피함). 경로 `/ws/{wsId}/...`로 워크스페이스를 고르므로 **하나의 게이트웨이가 여러 워크스페이스를 동시에** 처리한다.
- 인증: Bearer 또는 `x-api-key` = 워크스페이스 토큰(상수 시간 비교). `Host`는 `127.0.0.1`/`localhost`만 허용한다.
- 엔드포인트: `POST /v1/messages`(stream·non-stream), `POST /v1/messages/count_tokens`(지원하면 전달, 아니면 추정), `GET /v1/models`(별칭 목록).
- 업스트림 어댑터: Anthropic은 패스스루 + 모델 치환(MVP). OpenAI Chat은 Anthropic↔Chat 변환(툴 호출, thinking↔reasoning_content, usage, stop_reason, SSE). OpenAI Responses는 Anthropic↔Responses 변환(후순위).
- 수명: 런처가 띄운 Desktop PID를 추적하고, 모두 종료된 뒤 10분이 지나면 스스로 종료한다(옵션: 트레이 상주).
- **설정은 DB에서 읽는다**: 게이트웨이는 `agentdock.db`를 읽기 전용으로 연다(WAL). 앱이 맵핑·프로바이더를 바꾸면 커밋 후 named pipe로 알리고, 게이트웨이는 해당 워크스페이스 캐시를 다시 읽는다. 모르는 `wsId`가 오면 DB를 한 번 더 조회하므로, 게이트웨이가 재시작돼도 따로 복구할 상태가 없다.
- 맵퍼 로직(별칭 해석, 프로토콜 변환)이 바뀌어도 DB 형식은 그대로다. 그래서 앱 업데이트만으로 모든 워크스페이스에 적용된다.
- Phase 0에서 확인한 요구사항: `/api/hello` 무인증 응답(R2), `anthropic-beta` 허용 목록(R5), 모르는 모델 폴백과 경고(R7).

---

## 4. 격리 수준 커스터마이징

### 4.1 항상 격리 (선택 불가 — 3P 인스턴스가 되는 원리 자체)
| 대상 | 위치 | 비고 |
|---|---|---|
| Desktop userData: 3P 설정, 환경설정, 창 상태, 캐시 | `<ws>\local\Claude-3p` | `LOCALAPPDATA` 재지정 |
| Desktop MCP 서버(`claude_desktop_config.json`의 `mcpServers`), 확장(DXT) | 같은 폴더 | → 4.3의 MCP 복사 옵션 |
| Code 탭 세션 목록·워크트리 기록 (`claude-code-sessions`, `git-worktrees.json`) | 같은 폴더 | F11 |
| Desktop이 내려받는 Claude Code 바이너리 (`claude-code\`) | 같은 폴더 | 워크스페이스마다 수백 MB. → 4.3의 공유 옵션 |
| Cowork VM 데이터 | 같은 폴더 | Phase 0에서 동작 확인 |

### 4.2 `.claude` 모드 — 세 가지 중 하나 (기본: **② 세션 격리 + 확장 공유**)

> GUI 표기 (결정 2026-12-02): 이 선택은 워크스페이스 화면의 **고급 설정**(기본 접힘)에 두고 **".claude 격리"**로 부른다. ① 격리 안 함 (`~/.claude` 그대로) / ② `.claude` 격리, 플러그인·스킬은 공유 (기본) / ③ `.claude` 완전 격리. "세션 격리"라는 말은 사이드바 세션 공유로 오해되므로 쓰지 않는다(앱 화면의 세션 공유는 어느 모드에서도 없다 — README 참고). 워크스페이스 목록에는 기본값이 아닐 때만 표시한다.

Cowork(Claude 모드)는 `.claude`를 쓰지 않으므로(R10), 이 선택은 **Code 탭에만** 영향을 준다. Cowork 세션은 항상 워크스페이스의 userData에 있다.

#### 항목 분류 (Claude Code 2.1.330의 자체 분류를 따름)
Claude Code는 셀프 호스팅 러너로 사용자 설정을 옮길 때 **세션·런타임 상태 목록**(`I_`)을 빼고 나머지를 **사용자 설정**으로 다룬다. 아래 모드는 이 경계를 그대로 쓴다.

| 축 | 항목 |
|---|---|
| **세션** | `projects\`(대화 본문 + 프로젝트별 메모리), `sessions\`, `todos\`, `file-history\`, `shell-snapshots\`, `session-env\`, `plans\`, `tasks\`, `history.jsonl`(프롬프트 기록), `.claude.json`(프로젝트 신뢰, 사용자 MCP 서버, 온보딩 상태) + Desktop 쪽 Code 세션 목록(userData `claude-code-sessions`) |
| **확장** | `plugins\`(`installed_plugins.json`, `known_marketplaces.json`, `marketplaces\`, `cache\`, `synced\`), `skills\`, `commands\`, `agents\`, `output-styles\`, `workflows\`, `routines\` + `settings.json`의 `enabledPlugins`, `extraKnownMarketplaces` 키 |
| 축 없음 (항상 워크스페이스 소유) | `settings.json`의 나머지 키(model, permissions, hooks, statusLine 등), `settings.local.json`, `keybindings.json`, `CLAUDE.md`, 런타임 캐시(`statsig`, `cache`, `logs`, `backups`, `ide`, `state` 등) |

#### 링크 제약 (실측)
- **폴더**는 정션으로 실시간 공유할 수 있다(관리자 권한 불필요).
- **파일**은 실시간 공유할 수 없다. Claude Code는 설정 파일을 임시 파일에 쓴 뒤 바꿔치기(`.tmp.<pid>` → rename)해서 **하드링크가 끊긴다**(`.claude.json`으로 확인: 링크 수 2→1). 심볼릭 링크는 개발자 모드(이 PC는 꺼짐)나 관리자 권한이 필요하고, Claude Code가 `Refusing to write through symlink`로 쓰기를 거부한다.
- 예외: `history.jsonl`은 잠금을 건 **이어쓰기**라 하드링크가 유지된다.
- 그래서 파일은 워크스페이스가 소유하고, 필요한 키만 실행할 때 `~/.claude` → 워크스페이스로 **한 방향 병합**한다.

#### 세 가지 모드 (결정 2026-12-02: 세션만 `~/.claude`로 잇는 조합과 세션 그룹은 복잡도 때문에 제외)
| 모드 (DB `claude_mode`) | 구현 | 세션 | 플러그인·스킬 |
|---|---|---|---|
| ① `user` — **`~/.claude` 그대로** | `CLAUDE_CONFIG_DIR`을 설정하지 않는다. 기본 인스턴스와 같은 `~/.claude`, `~/.claude.json`을 쓴다. `<ws>\claude`는 만들지 않는다 | 공유 | 공유 |
| ② `isolated` — **세션 격리 + 확장 공유 (기본)** | `CLAUDE_CONFIG_DIR=<ws>\claude`. 확장 축의 폴더(`plugins`, `skills`, `commands`, `agents`, `output-styles`, `workflows`, `routines`)를 `~/.claude\…`로 정션하고 `CLAUDE_CODE_PLUGIN_CACHE_DIR=~/.claude\plugins`를 넘긴다(F9: Desktop UI는 정션을, Claude Code는 env를 본다). 실행할 때 `~/.claude\settings.json`의 `enabledPlugins`, `extraKnownMarketplaces` 중 워크스페이스에 없는 항목만 워크스페이스 `settings.json`에 추가한다(워크스페이스 값이 이김) | 격리 | 공유 |
| ③ `isolated-all` — **완전 격리** | `CLAUDE_CONFIG_DIR=<ws>\claude`, 링크 없음 | 격리 | 격리 |

병합 규칙(②): `~/.claude` 쪽에 있는 키는 그 값으로 덮고, 워크스페이스에만 있는 키는 남긴다. 반대 방향(워크스페이스 → `~/.claude`)으로는 쓰지 않는다.

#### ②·③의 초기값
- `settings.json`: 새로 시작 / **생성 시 1회 복사**(기본). 어떤 경우든 `env`의 `ANTHROPIC_*` 키는 복사하지 않는다(R7 누수 방지).
- `CLAUDE.md`: 없음 / 생성 시 1회 복사 / **참조**(기본) — 워크스페이스 `CLAUDE.md`에 `@~/.claude/CLAUDE.md` 가져오기 한 줄만 둔다(Claude Code의 `@` import). 사용자 메모리는 읽되 워크스페이스는 자기 내용을 따로 가질 수 있다.

#### Desktop 사이드바(Code 세션 목록)와의 관계
- 사이드바 목록은 모드와 상관없이 **항상 워크스페이스별**이다(`<ws>\local\Claude-3p\claude-code-sessions`, 세션 그룹 없음 — 2.5).
- ②·③: 목록과 본문(`<ws>\claude\projects`)이 둘 다 그 워크스페이스 폴더 안에 있다.
- ①: 본문은 `~/.claude\projects`에 쌓인다. 다른 워크스페이스나 기본 인스턴스의 사이드바에는 보이지 않지만, CLI `claude --resume`으로는 같은 `~/.claude`를 쓰는 세션을 이어볼 수 있다.

#### 플러그인 경로 꼬임 문제와 대응 (실측, 2026-12-02)
플러그인 메타데이터는 **절대 경로**를 기록한다: `installed_plugins.json`의 `installPath`, `known_marketplaces.json`의 `installLocation`.

scratchpad의 가짜 사용자 `.claude`(플러그인 폴더 복사본)로 재현한 결과:
| 상황 | 기록된 `installPath` |
|---|---|
| 워크스페이스에서 설치, **정션만** | `<ws>\.claude\plugins\cache\…` ← **정션을 거친 워크스페이스 경로가 공유 파일에 들어간다** |
| 워크스페이스에서 설치, 정션 + `CLAUDE_CODE_PLUGIN_CACHE_DIR` | `~/.claude\plugins\cache\…` (정상) |
| 기본 인스턴스에서 설치 | `~/.claude\plugins\cache\…` (정상) |
- 마켓플레이스 갱신(`plugin marketplace update`)은 정션만 쓴 경우에도 `installLocation`을 바꾸지 않았다.
- 워크스페이스를 옮기거나 지운 뒤에도 **Claude Code는** 자기 플러그인 폴더 기준으로 경로를 다시 계산해서 정상 로드했다. 하지만 `installed_plugins.json`의 잘못된 경로는 그대로 남았다.
- **Desktop은** 기록된 `installPath`를 그대로 쓴다(플러그인 정보 읽기, 삭제). 또 Desktop은 `CLAUDE_CODE_PLUGIN_CACHE_DIR`를 무시하고 `<CLAUDE_CONFIG_DIR>\plugins`(정션 경로)를 본다(F9). 그래서 Desktop UI에서 설치하면 워크스페이스 경로가 기록될 위험이 남는다.

대응(확장 공유 ①②):
1. `CLAUDE_CODE_PLUGIN_CACHE_DIR=~/.claude\plugins`를 **항상** 넘긴다. Claude Code 경유 설치는 이것으로 정상 경로가 기록된다.
2. **경로 정규화기**: 런처가 실행할 때마다, 그리고 게이트웨이 프로세스가 실행 중에 `~/.claude\plugins\installed_plugins.json`과 `known_marketplaces.json`을 감시해서, `~/.agent-dock\workspaces\<id>\claude\plugins\`로 시작하는 경로를 `~/.claude\plugins\`로 바꿔 쓴다. Claude Code의 바꿔치기 쓰기와 겹치지 않도록 내용에 워크스페이스 경로가 있을 때만, 짧게 재시도하며 쓴다.
3. 정규화 대상은 `~/.agent-dock\workspaces\*\claude\plugins\` 패턴으로 찾는다(삭제된 워크스페이스가 남긴 경로도 고친다).
4. `enabledPlugins`는 설치한 쪽의 `settings.json`에만 기록된다. 그래서 워크스페이스에서 설치한 플러그인은 그 워크스페이스에서만 켜진다(사용자 → 워크스페이스 한 방향 병합 규칙과 일치). GUI에 "공유 플러그인의 설치·삭제는 기본 인스턴스에서 하는 것을 권장" 안내를 둔다.
5. Desktop UI에서 설치할 때 실제로 어떤 경로가 기록되는지는 Phase 1에서 확인한다(정규화기가 있으면 결과와 무관하게 복구된다).

#### 주의
- 확장 공유(①②)에서 워크스페이스가 플러그인을 설치·삭제하면 `~/.claude\plugins`가 바뀐다 → 기본 인스턴스에도 반영된다. GUI에 표시한다.
- `plugins\synced\`(공식 구독 조직이 동기화한 플러그인)는 3P 인스턴스와 공유해도 건드려지지 않았다(Phase 0, B 인스턴스).
- ①에서는 `~/.claude\settings.json`의 `env`가 새어 들어올 수 있다. 런처가 모델 관련 env를 항상 채워 막는다(R7).
- 정션 대상은 절대 경로(`~/.claude\…`)다. 런처가 실행할 때마다 검사하고 다시 만든다.

### 4.3 Desktop 쪽 공유 옵션
| 항목 | 방법 | 기본값 |
|---|---|---|
| Desktop MCP 서버 | 실행 때 기본 인스턴스의 `claude_desktop_config.json`(기본 인스턴스 userData `%LOCALAPPDATA%\Claude-Data\claude_pzs8sxrjxfjjc`, R16)에서 `mcpServers`를 복사 | 끔 |
| **Cowork VM 이미지** (`vm_bundles\`, 약 8.7GB) | **강제 공유**: VM 서비스가 실제 `%LOCALAPPDATA%\Claude-3p\vm_bundles`만 열고, 그 자리의 정션은 거부한다(R13). 그래서 그곳을 진짜 폴더로 두고 `<ws>\local\Claude-3p\vm_bundles` ⇒ 정션으로 연결한다 | 항상 |
| Claude Code 바이너리 (`claude-code\`, `claude-code-vm\`, 약 0.7GB) | 정션으로 공유. 업데이트가 겹칠 수 있어 실험적 | 끔 |

### 4.4 세션 실행 환경 (Code 탭 세션이 상속)
| 항목 | 방법 |
|---|---|
| Git 신원 | `GIT_CONFIG_GLOBAL=<ws>\git\gitconfig` (워크스페이스별 user.name/email) |
| GitHub CLI 로그인 | `GH_CONFIG_DIR=<ws>\git\gh` |
| 네트워크 | `HTTPS_PROXY` / `NO_PROXY` / `NODE_EXTRA_CA_CERTS` |
| 임시 폴더 | `CLAUDE_CODE_TMPDIR=<ws>\tmp` |
| 자유 env | 키-값 표 (예약어 `LOCALAPPDATA`, `CLAUDE_CONFIG_DIR`, `ANTHROPIC_*`는 편집을 막는다) |

### 4.5 격리할 수 없는 것 (OS 통합 — 알려진 한계로 GUI에 표시)
| 항목 | 현상 | 대응 |
|---|---|---|
| 작업 표시줄 | 모든 인스턴스가 같은 AppUserModelID로 묶인다 | 바로가기 아이콘으로만 구분 |
| 점프 목록 | 마지막에 실행한 인스턴스가 덮어쓴다 | 한계로 표시 |
| `claude://` 딥링크 | 패키지에 등록돼 있어 기본 인스턴스로 간다 | 3P는 로그인이 없어 영향이 작다 |
| 전역 단축키(Quick Entry) | 먼저 뜬 인스턴스만 등록된다 | 한계로 표시 |
| "로그인 시 자동 실행" | 워크스페이스 인스턴스에서 켜면 env 없이 **기본 인스턴스**가 등록될 수 있다 | 켜지 말라고 안내. AgentDock 자체 자동 실행 기능으로 대체(Phase 4) |
| Claude in Chrome 네이티브 호스트 | 한 인스턴스에만 연결된다 | 한계로 표시 |

---

## 5. GUI (WinUI 3)
CC Switch처럼 앱이 프로바이더와 워크스페이스를 직접 관리한다. 모든 화면은 `~/.agent-dock\agentdock.db`를 읽고 쓴다.
- **워크스페이스 목록**: 이름, 아이콘, 프로바이더, 맵핑 요약, 상태(실행 중/중지), 고정·정렬, [실행] [바로가기] [폴더 열기] [복제] [삭제]. 삭제는 DB 행과 `<ws>` 폴더를 함께 지운다(확인 대화상자에서 지울 대상과 용량을 보여준다).
- **프로바이더 목록**: 프로바이더를 따로 관리하고 여러 워크스페이스에서 고른다. API 키를 바꾸면 그 프로바이더를 쓰는 워크스페이스 모두에 적용된다. API 키가 풀리지 않으면(다른 PC 등) 다시 입력하라고 표시한다(2.4).
- **새 워크스페이스 마법사**: ① 이름·아이콘(2.7) → ② 프로바이더(목록에서 고르거나 새로 만들기: 프리셋 또는 직접 입력) → ③ 맵핑(haiku/sonnet/opus + 1M) → ④ `.claude` 모드: `~/.claude 그대로` / **세션 격리 + 확장 공유(기본)** / 완전 격리(4.2) + 4.4 실행 환경 → ⑤ 바로가기 위치 → 생성. 폴더 위치는 묻지 않는다(`~/.agent-dock\workspaces\<id>`).
- **편집기**: 생성 후에도 같은 항목을 고친다. Desktop 재시작이 필요한 변경(모델 목록 라벨, 격리 옵션)은 "재시작 필요" 배지로 표시한다.
- **CC Switch에서 가져오기**(Phase 2): `~/.cc-switch/cc-switch.db`를 읽기 전용으로 열어 Claude 프로바이더와 맵핑(`ANTHROPIC_DEFAULT_*_MODEL`)을 `providers` 행으로 가져온다.
- **게이트웨이 패널**: 상태·포트, 워크스페이스별 최근 요청(시간, 별칭 → 업스트림, 상태, 지연, 토큰). 본문 로깅은 기본 꺼짐.
- **호환성 점검**: Desktop 버전을 감지하고, 임시 워크스페이스로 띄워 `main.log`에서 `3P mode active`와 모델 거부 경고를 확인한다.
- 기술: CommunityToolkit.Mvvm, Microsoft.Extensions.Hosting.

---

## 6. 단계

### Phase 0 — 검증 (모의 게이트웨이로 진행, 결과는 8절)
- [x] 모의 맵핑 게이트웨이(`spike/mock-gateway/server.mjs`) + 워크스페이스 스크립트(`spike/ws.ps1`)
- [x] 3P 부팅, 모델 선택 목록 라벨, Claude(Cowork) 모드 대화 왕복
- [x] Claude Code를 거친 툴 호출 왕복, `[1m]` 별칭, 티어 맵핑 (Desktop이 쓰는 것과 같은 바이너리로)
- [x] `settings.json` env와 실행 env의 우선순위
- [x] 3P 인스턴스 2개 + 기본 인스턴스 동시 실행
- [x] Claude Code 바이너리 다운로드, Cowork VM 다운로드가 재지정 상태에서 동작 (`Packages` 정션 불필요)
- [x] Desktop Code 탭에서 직접 대화 (R17, 사용자 확인)
- [x] Code 탭 세션 공유 — "세션 그룹"으로 가능함을 확인했으나 복잡도 때문에 채택하지 않음 (R14, R19, 2.5)
- [x] Cowork VM 부팅과 VM이 켜진 상태의 Cowork 대화 (R13, R18, R20)
- [ ] 플러그인을 하나 설치한 상태에서 격리+정션 워크스페이스의 Desktop 플러그인 화면 확인 (지금은 설치된 플러그인이 없어 비교 불가)
- [ ] 두 3P 인스턴스가 하나의 VM에서 **동시에** Cowork 작업을 돌릴 때 충돌 여부 (VM은 사용자당 하나로 공유됨, R18)
- [ ] 앱 자동 업데이트(MSIX)가 워크스페이스 인스턴스 실행 중에 어떻게 동작하는지

### Phase 1 — MVP (1~2주)
- Core: SQLite 스키마 v1과 마이그레이션(`~/.agent-dock\agentdock.db`), DPAPI, 워크스페이스 준비기(폴더·`Microsoft`·`vm_bundles` 정션, 3P 프로필, `.claude` 모드, 플러그인 경로 정규화), 런처(`launch --id`), `.lnk`, 아이콘 변환(.png → 다중 크기 .ico)
- Gateway: `/v1/messages`(+SSE), `/v1/models`, `count_tokens`, `/api/hello`, Anthropic 패스스루 + haiku/sonnet/opus 맵핑 + 1M + 응답 model 되돌리기, 토큰 인증, DB 읽기 + named pipe 변경 알림
- 격리: `.claude` 세 가지 모드(4.2)
- App: 워크스페이스 목록, 프로바이더 목록(직접 입력), 마법사, 편집기(맵핑 화면)
- **완료 기준**:
  1. 3P 워크스페이스 두 개를 바로가기로 기본 인스턴스와 **동시에** 띄워, 각각 맵핑된 모델로 Chat과 Code 탭이 정상 동작한다.
  2. **재설치 테스트**: 앱을 제거하고 다시 설치하면 `~/.agent-dock`에 있던 워크스페이스·프로바이더·맵핑·API 키·대화가 그대로 보이고 실행된다. 기존 `.lnk`도 그대로 동작한다.
  3. `<ws>`에서 `configLibrary`, 정션을 지워도 다음 실행에 자동으로 복구된다.
  4. `.claude` 세 모드를 각각 만들어 확인: ①에서 Code 탭 대화가 `~/.claude\projects`에 쌓이는지, ②에서 `~/.claude`에 설치한 플러그인이 Code 탭에 보이고 켜져 있는지(`enabledPlugins` 병합), `CLAUDE.md` 참조(`@` import)가 Windows 경로에서 동작하는지, Desktop UI로 플러그인을 설치했을 때 기록되는 `installPath`와 경로 정규화기의 복구(4.2).
  5. 아이콘: 워크스페이스마다 다른 아이콘이 바로가기와 앱 목록에 보이고, 아이콘을 바꾸면 `.lnk`도 바뀐다.

### Phase 2 — 범용성 (1~2주)
- Anthropic ↔ OpenAI Chat 변환(+SSE, 툴, reasoning), Anthropic ↔ Responses 변환
- 나머지 격리 옵션(4.2 전체, 4.3, 4.4), 프로바이더 프리셋, CC Switch 가져오기, 업스트림 모델 목록
- 게이트웨이 요청 로그 UI

### Phase 3 — 다듬기
- 트레이, 호환성 점검 자동화, 자동 실행, [백업] 버튼(캐시 제외 zip, 2.8), 재시도·장애 조치, 설치 프로그램

### 이후 — Codex
- `CODEX_HOME` 분리, `config.toml`의 `[model_providers.*]` + `wire_api="responses"`, Responses↔Chat 변환, 데스크탑 앱 다중 인스턴스 검증. (조사 메모: 커스텀 프로바이더는 Responses API만 지원하고 `wire_api="chat"`은 제거됨. `openai`·`ollama`·`lmstudio` 등은 예약된 ID.)

---

## 7. 위험과 대응
| 위험 | 대응 |
|---|---|
| 비공개 내부 동작(`LOCALAPPDATA` 기반 3P 폴더)에 의존 → Desktop 업데이트로 깨질 수 있음 | 호환성 점검 기능, 실패 시 명확한 오류. 3P 게이트웨이 자체는 Desktop이 공식 지원하는 기능이라 비교적 안정적 |
| 모델명 검증 규칙 변경 | 검증 규칙을 JSON 리소스로 분리, 로그 감시 |
| 공유 `.claude`의 env 누수(CC Switch 등) | 실행 전 감지·경고, Phase 0 검증 |
| 공유 플러그인·스킬의 동시 수정 경합 | Phase 0 검증, 필요하면 "설치·업데이트는 기본 인스턴스에서만" 안내 |
| 포맷 변환 정확도(툴 호출, 스트리밍, thinking) | CC Switch 테스트 포팅, 실제 SSE 녹화 기반 골든 테스트 |
| API 키 유출 | 키는 게이트웨이(DPAPI)에만. 클라이언트에는 로컬 토큰만, 루프백만 허용 |

---

## 8. Phase 0 결과 (2026-12-01, 모의 게이트웨이)

구성: `node spike/mock-gateway/server.mjs <config.json>`(포트 15731), `spike/ws.ps1 -Name A|B …`. 기본 인스턴스(공식 구독) + A(`.claude` 공유) + B(`.claude` 격리, plugins·skills 정션, `vm_bundles` 정션)를 동시에 실행했다.

| # | 확인 내용 | 결과 |
|---|---|---|
| R1 | 3P 부팅 | A·B 모두 `3P mode active`, `ConfigHealth healthy`, 로그인 화면 없음. 모델 선택 목록에 `labelOverride`가 그대로 보인다(`Haiku -> mock-a-haiku`) |
| R2 | 상태 확인 트래픽 | 부팅할 때 `POST /v1/messages`(haiku, `max_tokens:1`, 메시지 `"."`)를 보낸다. 대화 중에는 **인증 없이** `HEAD <base>/api/hello`를 보낸다 → **게이트웨이는 `/api/hello`에 토큰 없이 200을 줘야 한다** |
| R3 | Claude(Cowork) 모드 대화 | ✅ 왕복 성공. 제목 생성(haiku, 비스트리밍과 스트리밍)과 본 요청(스트리밍, 툴 38개, `claude-code-20250219` 등 베타 헤더)이 들어왔다. 응답의 `model`을 별칭으로 되돌려도 문제없다 |
| R4 | Claude Code 경유 툴 호출 | ✅ `tool_use` → PowerShell 실행 → `tool_result` → `end_turn`. `claude-sonnet-5-5[1m]`은 Claude Code가 접미사를 떼고 보내며 1M 컨텍스트로 인식한다 |
| R5 | `anthropic-beta` | 요청마다 최대 8개(`context-management`, `advanced-tool-use`, `per-turn-control` 등). **Anthropic이 아닌 업스트림으로 보낼 때는 허용 목록으로 걸러야 한다** |
| R6 | Desktop → Code 세션 전달 방식 | Desktop은 `ANTHROPIC_BASE_URL=<gateway>`와 빈 `ANTHROPIC_API_KEY`/`ANTHROPIC_AUTH_TOKEN`을 **환경 변수**로 넘긴다(코드 `Hrs()`) |
| R7 | `settings.json` env vs 실행 env | **실행 env가 이긴다**: `ANTHROPIC_BASE_URL`, `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_MODEL`, `ANTHROPIC_DEFAULT_*_MODEL` 모두. **하지만 실행 env에 없는 키는 `settings.json`에서 새어 들어온다**(`ANTHROPIC_MODEL=glm-4.6`이 게이트웨이까지 옴) → 런처가 `ANTHROPIC_DEFAULT_{HAIKU,SONNET,OPUS}_MODEL`(+`ANTHROPIC_SMALL_FAST_MODEL`, `CLAUDE_CODE_SUBAGENT_MODEL`)을 별칭으로 채워 넣는다. 게이트웨이는 모르는 모델명이 오면 Sonnet 슬롯으로 보내고 경고를 남긴다 |
| R8 | 동시 실행 | ✅ 기본 + A + B가 함께 떠 있는 상태에서 A·B가 각자의 맵핑으로 응답. 기본 인스턴스에는 영향 없음 |
| R9 | 디스크 | 워크스페이스 하나에 **약 9.5GB**: Cowork VM `rootfs.vhdx` 7.4GB + `rootfs.vhdx.zst` 1.3GB + Claude Code 바이너리 두 벌(Windows용, VM용) 0.7GB. 첫 VM 다운로드가 끝나면 **Desktop이 스스로 재시작**한다(창 id와 pid가 바뀜 → GUI의 실행 상태 추적은 pid가 아니라 워크스페이스 로그와 프로세스 명령줄로 해야 한다). 3P에는 VM을 끄는 설정이 없다(`secureVmFeaturesEnabled`는 1P 전용) → `vm_bundles` 공유를 기본값으로 켠다 |
| R10 | Cowork와 `.claude` | Cowork(Claude 모드) 세션은 userData의 `local-agent-mode-sessions\`에 저장되고 `CLAUDE_CONFIG_DIR`을 쓰지 않는다. 스킬도 userData로 따로 동기화된다. → **`.claude` 격리 옵션은 Code 탭에만 영향을 준다**(GUI 설명에 명시) |
| R11 | 시스템 부작용 | `Microsoft` 정션이 있으면 "연결 프로그램" 삭제가 일어나지 않는다. 워크스페이스 인스턴스도 `HKCU\Software\Classes\claude`를 **Store 앱 exe로** 다시 쓴다(정상 상태와 같다). `Run` 키 등록 없음. 실제 `%LOCALAPPDATA%\Claude-3p`는 비어 있는 채로 유지된다 |
| R12 | 창 구분 | 모든 인스턴스의 창 제목이 "Claude"다. 작업 표시줄에서 구분할 방법은 바로가기 아이콘뿐이다 |

| R13 | **Cowork VM 경로는 고정** | `cowork-svc`(Store 패키지 서비스)는 Desktop이 넘긴 경로를 쓰지 않는다. 호출자 토큰으로 사용자 프로필을 구하고, 앱에서는 userData 폴더 **이름**만 받아 `%USERPROFILE%\AppData\Local\Claude-3p\vm_bundles\claudevm.bundle\`를 연다. 그래서 워크스페이스에서는 `VHDX file not found: …\AppData\Local\Claude-3p\…`가 났다. 그 자리에 정션을 두면 `is a symlink or junction, refusing to open`으로 거부한다. → **실제 `%LOCALAPPDATA%\Claude-3p\vm_bundles`를 진짜 폴더로 두고, 워크스페이스의 `vm_bundles`를 그쪽으로 정션**한다(`ws.ps1`에 반영). 결과적으로 모든 3P 워크스페이스는 **VM 이미지를 하나만** 쓴다(선택이 아니라 강제). 수정 후 VM이 실제로 부팅되는지, 두 인스턴스가 동시에 VM을 쓸 수 있는지는 사용자 확인 대기 |
| R14 | **Code 세션 목록 구조** | `<userData>\claude-code-sessions\<ant-did>\<org>\local_<id>.json`(색인)과 `<CLAUDE_CONFIG_DIR>\projects\<cwd>\<cliSessionId>.jsonl`(본문)로 나뉜다. 3P의 org는 항상 `00000000-0000-4000-8000-000000000001`이고, `ant-did`는 인스턴스마다 무작위다 → `.claude`를 공유해도 **목록이 안 보인 이유**. → "세션 그룹": 같은 그룹의 워크스페이스는 `ant-did`를 복사해 같게 하고, `claude-code-sessions`를 그룹 폴더로 정션한다. 본문도 같이 봐야 하므로 `.claude`를 공유하거나, 격리했다면 `projects`만 정션한다(`-SessionGroup`, `-ShareProjects`). Code 모드 사이드바에서 서로의 세션이 보이는지는 사용자 확인 대기 |
| R15 | Cowork 세션 | `<userData>\local-agent-mode-sessions\<did 앞 8자리>\…`에 따로 저장된다(`plugin-cache`, `skills-plugin`도 같은 폴더). 같은 `ant-did`를 쓰면 같은 하위 폴더 이름을 쓰게 된다. 공유는 VM 상태와 엮여 있어서 지금은 하지 않는다 |
| R16 | 1P ↔ 3P 세션 공유 | 기본 인스턴스(1P)의 userData는 `%LOCALAPPDATA%\Claude-Data\claude_pzs8sxrjxfjjc`이고 org ID가 실제 조직 ID다 → 3P 워크스페이스와 목록을 공유할 수 없다(대화 본문은 `~/.claude` 공유로 남는다) |

| R17 | Code 탭 | ✅ 사용자가 직접 Code 탭에서 대화했고, 요청이 게이트웨이로 왔다(`claude-cli/2.1.330 (external, claude-desktop…)`, 툴 116개, `count_tokens` 다수). 맵핑도 정상 |
| R18 | VM 수정 후 | ✅ VHDX 오류 사라짐. A·B 모두 `Startup complete`. B는 `VM startup already in progress, waiting...` → **VM은 사용자당 하나이고 3P 인스턴스들이 같이 쓴다** |
| R19 | 세션 그룹 동작 | ✅ 기존 세션은 양쪽에 보이고, 열면 본문이 다시 읽혀 동기화된다. ⚠️ **새로 만든 세션은 상대 인스턴스를 재시작해야 목록에 나타난다**(Desktop이 목록을 시작할 때만 읽고 폴더를 감시하지 않는다. B 재시작 후 A의 새 세션이 나타나는 것으로 확인) |
| R20 | VM이 켜진 상태의 Cowork | ✅ 프로필에 `coworkEgressAllowedHosts: ["127.0.0.1","localhost"]`를 넣고 재시작하자 VM이 켜진 상태에서 Cowork 대화가 왕복했다(`claude-cli/2.1.330 (external, local-agent, agent-sdk/0.3.330)`, 툴 38개). 허용 목록 형식은 `*`, `localhost`, `host[:port]`, `*.host[:port]`이고, `$defaults` 같은 잘못된 값이 섞이면 Desktop이 "구성을 확인해야 할 수 있습니다" 배너를 띄운다. VM 로그의 `API reachability: UNREACHABLE`은 그대로 찍히지만 대화에는 영향이 없었다. API 트래픽은 호스트 쪽에서 중계되는 것으로 보인다. 허용 목록이 꼭 필요했는지는 분리 검증하지 않았다(넣어 두는 쪽으로 결정) |

계획 반영 사항:
- 세션: "세션 그룹"과 그에 딸린 "다른 인스턴스 새로고침" 버튼은 2026-12-02 결정으로 채택하지 않는다(2.5). R14·R19는 확인 기록으로만 남긴다
- VM: 실제 `Claude-3p\vm_bundles` 하나를 공유 캐시로 쓴다(R13). "워크스페이스마다 VM 따로"는 불가능하므로 옵션에서 뺀다
- 게이트웨이: `/api/hello` 무인증 응답(R2), 베타 헤더 허용 목록(R5), 모르는 모델 폴백과 경고(R7)
- 런처: 모델 관련 env를 항상 채워 넣는다(R7). 실행 상태는 pid가 아니라 워크스페이스 단위로 추적한다(R9)
- 격리 기본값: `vm_bundles` 공유 켬(R9). `.claude` 옵션은 "Code 탭 전용"이라고 표시(R10)

## 9. 실험 기록 (재현용, 데이터는 세션 scratchpad `cd-spike\`, `p0\`)
1. `CLAUDE_USER_DATA_DIR` + ShellExecute → 즉시 종료, 폴더 비어 있음
2. `--user-data-dir="<dir>"` → 별개 인스턴스(1P). 3P 모드에서는 무시됨(코드)
3. `LOCALAPPDATA=<fake>` + `--user-data-dir` → env 전달 확인, "연결 프로그램" 레지스트리 삭제 부작용 발견
4. `LOCALAPPDATA=<fake>`(+`Microsoft` 정션) + 2.2절 3P 파일 → `3P mode active`, `claude-glm-4-6` 거부, 경로 붙은 게이트웨이 URL 수락, 부작용 없음
5. `CLAUDE_USER_DATA_DIR` + 환경 블록 직접 전달 + 3P 파일 → 즉시 종료(무시됨 재확인)
6. 앱 폴더(763MB)를 패키지 밖으로 복사 + `CLAUDE_USER_DATA_DIR` → env 무시, `%APPDATA%\Claude` 사용, `HKCU\Software\Classes\claude` 가로챔 → 키·데이터·복사본을 삭제해 원상 복구
