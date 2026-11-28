# corekeeper-mcp (한국어)

[Core Keeper](https://store.steampowered.com/app/1621690/Core_Keeper/)용 인게임
[MCP](https://modelcontextprotocol.io) 서버입니다. Claude Code, Claude Desktop 같은 AI 에이전트가
게임 안 캐릭터 주변 상태를 읽고 직접 조작할 수 있게 해 줍니다.

English: [README.md](README.md)

> **현재 상태: MVP이며, 실제 게임에서는 아직 한 번도 돌려 보지 못했습니다.**
> MCP 서버, 브리지 프로토콜, 모드 내부 로직은 자동 테스트로 확인했습니다. 하지만 인게임 모드는
> Core Keeper와 Unity가 없는 환경에서 작성했기 때문에 **게임이 컴파일하거나 로드한 적이 없습니다.**
> 처음 실행할 때 이름 몇 개를 고쳐야 할 가능성이 높습니다.
> 무엇을 테스트했고 무엇을 못 했는지, 첫 실게임 실행용 체크리스트는
> [docs/VERIFICATION.md](docs/VERIFICATION.md)에 있습니다. 실게임을 제외한 나머지는 내장된
> 모의 게임으로 지금 바로 써 볼 수 있습니다([게임 없이 써 보기](#게임-없이-써-보기)).

## 구성

```
Claude Code / Claude Desktop ── MCP (stdio) ──> server/  ── TCP 127.0.0.1:8765 ──> CoreKeeperMCP 모드 ──> Core Keeper
```

| 도구 | 하는 일 |
|---|---|
| `get_status` | 게임 연결 여부, 월드 로드 여부 |
| `get_player` | 위치, 타일 좌표, 체력 |
| `get_inventory` | 인벤토리 아이템 |
| `scan_tiles` | 플레이어 주변 타일의 ASCII 지도(벽, 바닥, 물 등) |
| `scan_entities` | 주변 생물, 가축, 적, 떨어진 아이템, 설치물 |
| `inspect_entity` | 플레이어나 스캔한 엔티티의 ECS 컴포넌트 원본 |
| `move`, `move_to`, `stop` | 방향 이동 / 좌표로 이동(직선 이동, 길찾기 없음) / 정지 |
| `teleport` | 게임 자체의 텔레포트 동작 |
| `mine_tile`, `place_item`, `interact` | 장착 아이템 사용(채굴), 아이템 설치, 상호작용. **실험적** |
| `get_input_schema`, `raw_input` | 게임 입력 구조체를 직접 들여다보고 조작(디버깅용) |

좌표: `x`는 동쪽으로, `z`는 북쪽으로 증가하며 1 단위가 타일 1칸입니다.

## 준비물

- Node.js 20 이상 (MCP 서버용)
- 실게임용: Steam판 Core Keeper, 공식
  [Core Keeper Mod SDK](https://github.com/Pugstorm/CoreKeeperModSDK)와 그 README가 요구하는 Unity 버전
- 전체 테스트 실행용: .NET SDK 8

## 설치

### 1. MCP 서버 빌드

```bash
git clone https://github.com/cheapbutsimilar/corekeeper-mcp.git
```

```bash
cd corekeeper-mcp/server
```

```bash
npm install
```

```bash
npm run build
```

### 2. MCP 클라이언트에 등록

`server/dist/src/index.js`의 절대 경로를 사용하세요.

**Claude Code**

```bash
claude mcp add corekeeper -- node /절대/경로/corekeeper-mcp/server/dist/src/index.js
```

**Claude Desktop**: `claude_desktop_config.json`(설정 → 개발자 → 구성 편집)에 아래를 넣고 앱을 다시 시작합니다.

```json
{
  "mcpServers": {
    "corekeeper": {
      "command": "node",
      "args": ["/절대/경로/corekeeper-mcp/server/dist/src/index.js"]
    }
  }
}
```

Windows에서는 경로를 `C:\\경로\\corekeeper-mcp\\server\\dist\\src\\index.js`처럼 씁니다.

서버는 게임보다 먼저 켜도 됩니다. 첫 도구 호출 때 게임에 연결하고, 게임을 다시 켜면 자동으로 다시 연결합니다.

### 3. 인게임 모드 빌드·설치

아직 실행해 보지 못한 부분입니다. 절차는 SDK의 기본 작업 흐름을 따릅니다.

1. [Core Keeper Mod SDK](https://github.com/Pugstorm/CoreKeeperModSDK)를 README대로 준비하고 Unity에서 엽니다.
2. **PugMod → Open Mod SDK Window**를 엽니다. **Update SDK** 탭에서 Core Keeper 설치 폴더를 고르고
   **Update Game Files**를 누릅니다.
3. **Mod Management** 탭에서 이름이 `CoreKeeperMCP`인 모드를 만듭니다. SDK가 `Assets/CoreKeeperMCP/`
   폴더와 설정 자산, 어셈블리 정의를 만들어 줍니다.
4. 이 저장소의 `mod/CoreKeeperMCP/Bridge`, `mod/CoreKeeperMCP/Game` 두 폴더를 `Assets/CoreKeeperMCP/`
   안으로 복사합니다. `mod/stubs`와 `mod/harness`는 **복사하지 마세요.** 테스트 전용이라 실제 Unity·게임
   타입과 충돌합니다.
5. 모드 설정 자산(`Assets/CoreKeeperMCP/CoreKeeperMCP.asset`)을 선택하고 **Skip Safety Checks**와
   **Accesses Extra Assemblies**를 둘 다 켭니다. 모드가 `System.Net`(로컬 소켓), `System.Reflection`,
   `System.AppDomain`, `System.Diagnostics`를 쓰는데, 스크립트 모드에는 기본적으로 막혀 있기 때문입니다.
   공식 모딩 문서의 ["Scripting Restrictions"](https://github.com/Pugstorm/CoreKeeperModDocs/blob/main/modding-documentation/creating-mods/creating-a-mod/creating-mods-via-scripts-and-prefabs.md)
   절이 이 항목들을 제한 목록에 두고, 두 옵션을 체크하면 제한이 풀린다고 설명합니다. 이렇게 빌드한 모드에는
   안전 검사를 건너뛰었다는 태그가 붙습니다.
6. **Build and Install Mod**를 누른 뒤 Core Keeper를 실행하고 월드에 들어갑니다.
7. 게임 로그에 `[CoreKeeperMCP] bridge listening on 127.0.0.1:8765`가 찍혔는지 확인합니다. Windows에서
   Unity 로그는 보통 `%USERPROFILE%\AppData\LocalLow\Pugstorm\Core Keeper\Player.log`에 있습니다.

그다음 에이전트에게 `get_status`를 호출하게 하고, [docs/VERIFICATION.md](docs/VERIFICATION.md)의
체크리스트를 위에서부터 진행하세요.

빌드가 실패하거나 도구가 `unsupported`를 돌려주면, 그게 예상되는 첫 실행 문제입니다. 오류가 파일 위치를
알려 주거나 게임에 실제로 있는 이름 목록을 보여 줍니다. 추측한 이름은 모두
[`mod/CoreKeeperMCP/Game/GameNames.cs`](mod/CoreKeeperMCP/Game/GameNames.cs) 한 파일에 모여 있습니다.

## 게임 없이 써 보기

서버에는 같은 프로토콜로 동작하는 모의 게임이 들어 있고, 작은 동굴을 흉내 냅니다.

```bash
cd corekeeper-mcp/server
```

```bash
npm run mock
```

켜 둔 채로 위에서 등록한 MCP 클라이언트에서 예를 들어 이렇게 요청해 보세요:
"Core Keeper 상태 확인하고, 플레이어 주변 지도를 보여 준 다음, 소한테 걸어가 줘."

모의 게임은 도구를 써 보고 개발하기 위한 것입니다. 월드와 규칙은 지어낸 것이며 실제 게임과 다릅니다.

## 설정

| 환경 변수 | 기본값 | 의미 |
|---|---|---|
| `CKMCP_PORT` | `8765` | 브리지 포트. 게임과 MCP 서버 양쪽에 같은 값을 줍니다 |
| `CKMCP_HOST` | `127.0.0.1` | MCP 서버가 게임을 찾는 주소 |
| `CKMCP_TOKEN` | 없음 | 선택 사항인 공유 비밀값. 게임을 이 값과 함께 켰다면 MCP 서버도 같은 값을 보내야 합니다 |

브리지는 `127.0.0.1`에서만 수신합니다. 내 PC에서 그 포트에 접속할 수 있는 프로그램은 캐릭터를 조작할 수
있으니, PC를 다른 사용자와 같이 쓴다면 `CKMCP_TOKEN`을 설정하세요.

## 실게임에서 확인이 필요한 것 (요약)

- 모드가 Mod SDK(Unity)에서 컴파일되는지, 게임이 Skip Safety Checks + Accesses Extra Assemblies 모드를 로드하는지
- 게임 런타임에서 소켓·스레드·리플렉션이 허용되는지
- 입력 주입으로 실제로 캐릭터가 움직이는지
- 추측한 이름들: 체력·진영 컴포넌트, 인벤토리 버퍼, `ClientInput`의 버튼·조준·슬롯 멤버
- 멀티플레이 참가자(비호스트) 환경, Windows에서의 동작

자세한 구분과 단계별 체크리스트는 [docs/VERIFICATION.md](docs/VERIFICATION.md)(영문)에 있습니다.
설계 판단과 버린 대안은 [docs/DESIGN.md](docs/DESIGN.md)(영문)에 있습니다.

## 개발

```bash
dotnet build -c Release mod/harness
```

```bash
cd server && npm test
```

`npm test`는 서버를 빌드하고 전체 테스트를 실행합니다. .NET 하네스가 빌드되어 있지 않으면 해당 테스트는
안내 메시지와 함께 건너뜁니다.

## 라이선스

MIT. Pugstorm, Fireshine Games와 무관한 비공식 프로젝트입니다.
