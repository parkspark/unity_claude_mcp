# 사용예시
![사용예시](image/0703.gif)


# Unity MCP

Claude Code에서 실행 중인 Unity Editor를 컨트롤하는 MCP 서버.

## 구조

```
Claude Code ──stdio──> server.py (Python MCP 서버)
                          │ TCP 127.0.0.1:8722 (JSON line)
                          ▼
        UnityMcpBridge.cs (Unity 에디터 브리지, TcpListener)
```

- **브리지**: 저장소의 `UnityBridge/UnityMcpBridge.cs`를 유니티 프로젝트
  `Assets/Editor/McpBridge/UnityMcpBridge.cs`로 복사.
  에디터가 켜져 있으면 `[InitializeOnLoad]`로 자동 기동. 콘솔에 `[McpBridge] Listening on 127.0.0.1:8722` 로그가 뜨면 준비 완료.
- **MCP 서버**: `server.py` (FastMCP, stdio). 각 툴 호출을 TCP로 브리지에 전달.

## 설치

1. `UnityBridge/UnityMcpBridge.cs`를 유니티 프로젝트의
   `Assets/Editor/McpBridge/UnityMcpBridge.cs`로 복사합니다.
   Newtonsoft.Json과 Unity Input System 패키지가 필요합니다.
2. MCP 서버 등록:
   ```
   claude mcp add --scope user unity -- uv --directory C:\Users\park\Desktop\dev_tool\unity_mcp run server.py
   ```

## 제공 툴

| 툴 | 설명 |
|---|---|
| `unity_ping` / `unity_get_state` | 연결 확인, 에디터 상태(플레이/컴파일/씬) |
| `unity_get_hierarchy` / `unity_get_gameobject` | 씬 계층구조, 오브젝트 상세 |
| `unity_create_gameobject` / `unity_modify_gameobject` / `unity_delete_gameobject` | 오브젝트 생성·수정·삭제 |
| `unity_create_gameobjects` | 여러 GameObject를 한 번에 배치 생성 |
| `unity_add_component` / `unity_remove_component` / `unity_set_component_property` | 멱등 컴포넌트 추가, 중복 제거, 프로퍼티 설정 |
| `unity_create_material` | URP Lit 머티리얼 생성 + 렌더러에 할당 |
| `unity_play_mode` | play / pause / unpause / stop |
| `unity_execute_menu_item` | 아무 에디터 메뉴나 실행 (예: `File/Save Project`) |
| `unity_read_console` | 최근 콘솔 로그 조회 |
| `unity_create_scene` / `unity_open_scene` / `unity_save_scene` | 네이티브 대화상자 없이 씬 생성·열기·저장 |
| `unity_list_assets` | Assets 트리 에셋 검색과 결과 수 제한 |
| `unity_refresh_assets` | AssetDatabase.Refresh (외부에서 수정한 스크립트 컴파일) |
| `unity_screenshot` | game/scene 뷰 카메라 캡처 → 상위 폴더 자동 생성 후 PNG 경로 반환 |
| `unity_send_key` / `unity_get_input_state` | Input System 키 시뮬레이션과 held/pending release 조회 |

## v0.2.1 안전성

- 씬·컴포넌트·머티리얼 편집 명령은 플레이 모드 여부를 변경 전에 검사하므로
  오류 응답 전에 일부 값만 적용되는 상태가 발생하지 않습니다.
- `unity_add_component`는 기본적으로 멱등이며 기존 컴포넌트가 있으면
  `alreadyPresent=true`를 반환합니다. 의도적으로 여러 개가 필요할 때만
  `allow_multiple=true`를 사용합니다.
- `unity_remove_component`는 첫 일치 컴포넌트 또는 `remove_all=true`로 중복 전체를
  Undo 가능하게 제거합니다. `Transform`은 제거할 수 없습니다.
- `unity_modify_gameobject`의 새 parent는 다른 변경을 시작하기 전에 검증됩니다.
- `unity_get_input_state`로 tap 자동 해제 완료를 결정적으로 확인할 수 있습니다.

## 설정

- 포트 변경: 환경변수 `UNITY_MCP_PORT` (브리지·서버 양쪽에 적용, 기본 8722)

## 버전별 개선 사항

- **v0.1.0 — 기본 Unity Editor 브리지**
  - stdio MCP 서버와 TCP 기반 Unity Editor 브리지 연결
  - 계층·GameObject 조회, 오브젝트/컴포넌트/머티리얼 편집
  - 플레이 모드, 콘솔, 에셋 갱신과 스크린샷 제어

- **v0.2.0 — 대형 작업과 자동 검증 지원**
  - 여러 오브젝트를 한 번에 만드는 `unity_create_gameobjects` 배치 도구
  - 대화상자 없이 씬을 생성·열기·저장하는 전용 도구
  - 제한 가능한 에셋 검색과 도메인 리로드/포트 호핑 안정화
  - Input System 기반 `unity_send_key` tap/press/release 시뮬레이션

- **v0.2.1 — 편집 원자성과 중복 방지**
  - `unity_add_component` 기본 멱등 처리와 `unity_remove_component` 추가
  - 플레이 모드 편집 명령을 변경 전에 차단해 부분 적용 방지
  - parent 유효성을 오브젝트 변경 전에 검사
  - 스크린샷 상위 폴더 자동 생성
  - `unity_get_input_state`로 held 키와 tap 해제 예약 상태 확인

## 트러블슈팅

- **연결 실패**: 유니티가 켜져 있는지, 콘솔에 `[McpBridge] Listening` 로그가 있는지 확인.
  없으면 `Tools > MCP Bridge > Restart Listener` 메뉴 실행.
- **스크립트 추가 직후**: 유니티 창을 한 번 포커스해야 컴파일됨. 이후에는 `unity_refresh_assets`로 포커스 없이 컴파일 가능.
- **도메인 리로드**(플레이모드 진입, 스크립트 컴파일) 직후에는 브리지가 재기동되므로 몇 초 기다렸다 재시도.
