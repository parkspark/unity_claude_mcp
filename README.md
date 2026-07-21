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
| `unity_add_component` / `unity_set_component_property` | 컴포넌트 추가, 프로퍼티 설정 (리플렉션) |
| `unity_create_material` | URP Lit 머티리얼 생성 + 렌더러에 할당 |
| `unity_play_mode` | play / pause / unpause / stop |
| `unity_execute_menu_item` | 아무 에디터 메뉴나 실행 (예: `File/Save Project`) |
| `unity_read_console` | 최근 콘솔 로그 조회 |
| `unity_create_scene` / `unity_open_scene` / `unity_save_scene` | 네이티브 대화상자 없이 씬 생성·열기·저장 |
| `unity_list_assets` | Assets 트리 에셋 검색과 결과 수 제한 |
| `unity_refresh_assets` | AssetDatabase.Refresh (외부에서 수정한 스크립트 컴파일) |
| `unity_screenshot` | game/scene 뷰 카메라 캡처 → PNG 경로 반환 |
| `unity_send_key` | 플레이 모드에서 Input System 키 tap/press/release 시뮬레이션 |

## 설정

- 포트 변경: 환경변수 `UNITY_MCP_PORT` (브리지·서버 양쪽에 적용, 기본 8722)

## 트러블슈팅

- **연결 실패**: 유니티가 켜져 있는지, 콘솔에 `[McpBridge] Listening` 로그가 있는지 확인.
  없으면 `Tools > MCP Bridge > Restart Listener` 메뉴 실행.
- **스크립트 추가 직후**: 유니티 창을 한 번 포커스해야 컴파일됨. 이후에는 `unity_refresh_assets`로 포커스 없이 컴파일 가능.
- **도메인 리로드**(플레이모드 진입, 스크립트 컴파일) 직후에는 브리지가 재기동되므로 몇 초 기다렸다 재시도.
