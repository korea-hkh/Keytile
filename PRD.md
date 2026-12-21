# Keytile — 제품 요구사항 정의서 (PRD)

| 항목 | 내용 |
| :--- | :--- |
| **문서 개정** | Rev 3.1 (최종 자체 기술 리뷰 반영) |
| **최종 수정일** | 2026-12-21 |
| **대응 기술 문서** | [TRD.md](TRD.md) (Rev 3.1) |
| **지원 정책 (QA 범위)** | **Windows 11 x64** (현재 Microsoft 공식 지원 버전 — 기준 시점 25H2 이상에서 공식 QA 검증). 이전 Windows 11 빌드, Windows 10, ARM64는 Best-Effort(미보증). |
| **기술 스택** | C# / .NET 10 (`net10.0-windows`, WPF + Win32 P/Invoke) |
| **배포 모델 (v1.0)** | 포터블 ZIP (`Framework-Dependent x64` 기본 + `Self-Contained x64` 선택). *(전용 인스톨러는 v1.1 검토)* |

---

## 1. 제품 개요, 문제 정의 및 전략

### 1.1 문제 정의
Windows 11에는 기본 창 분할(`Win + 방향키` 1/2·1/4 분할, `Win + Z` Snap Layouts)과 **PowerToys FancyZones**가 존재하지만, 키보드 중심 파워유저에게 다음 공백이 남아 있습니다.
1. **Windows 11 기본 분할 / Snap Layouts:** 1/2·1/4 분할과 `Win + Z` 메뉴 접근은 가능하지만, **1/3·2/3 분할이나 임의의 커스텀 창 크기에 원하는 단축키를 1:1로 직접 할당**할 수 없고 `Win + Z`는 다단계 키 입력이 필요합니다.
2. **PowerToys FancyZones:** 커스텀 존과 `Win + 방향키` 순환 이동을 제공하지만, **특정 창 크기·위치에 개별 단축키를 직접 바인딩(macOS Magnet 방식)**하는 워크플로가 없으며 `Win` 키 중심 설계와 다기능 번들 구조로 인해 창 배치만 원하는 사용자에게 과도합니다.

### 1.2 타깃 사용자
- macOS Magnet / Rectangle / `vorssaint-utils`의 1:1 키보드 창 분할 워크플로에 익숙한 Windows 11 사용자.
- 개발자·문서 작업자·멀티태스킹 파워유저 등 단축키 한 번으로 1/2·1/3·4분할 및 커스텀 크기를 즉시 적용하려는 사용자.

### 1.3 핵심 차별점
1. **1:1 단축키 직접 바인딩:** 기본 분할 13종(1/2, 1/3·2/3, 4분할)과 커스텀 존 모두에 원하는 단축키를 직접 매핑.
2. **단일 목적 경량 Windows 데스크톱 앱:** 다기능 번들 없이 창 배치에만 집중해 관리형 WPF 환경에서도 트레이 유휴 메모리를 엄격한 상한 내로 유지.
3. **`Win` 키 충돌 배제 + 선택적 커스텀 스냅:** OS 시스템 단축키와 겹치는 `Win` 키를 배제하고, 커스텀 존에 한해 선택적 `Shift + 드래그` 베타 스냅을 결합(v1.2에서 레이아웃 확장).

### 1.4 비목표 (Non-Goals)
- 자동 강제 타일링 윈도우 매니저(i3, GlazeWM, Komorebi 등) 대체.
- 시스템 모니터링·클립보드·오디오 제어 등 올인원 유틸리티화.
- macOS / Linux 크로스 플랫폼 지원 및 타 계정 자격 증명(Over-the-shoulder) UAC 승격 지원.
- 게임 오버레이 및 안티치트/보안 솔루션 우회.
- v1.0 단계의 자동 업데이트 엔진 및 유료 코드 서명/전용 인스톨러 구축.

### 1.5 성공 지표 (Success Metrics)
- **초기 배치 완료 지연:** 단축키 입력 또는 드롭 확정 → 동기 1차/2차 `SetWindowPos` 완료 **`≤ 100ms` (p95)**. *(Chrome 비동기 DPI·Aero Snap 대응을 위한 `+120ms` 사후 검증은 별도 비동기 안정화 구간)*
- **배치 경계 정밀도:** 연속 리사이즈 표준 앱(탐색기·메모장·Chrome) 인접 분할 경계 오차 **`≤ 1px`** *(문자 셀 증분 터미널 앱은 `≤ 1 cell`)*.
- **오버레이 표시 지연:** `Shift` 입력 → 사전 워밍된 스냅 오버레이 표시 **`≤ 50ms`**.
- **유휴 리소스 상한 (Hard Ceiling):** 트레이 대기 상태(설정 창 닫힘) **CPU `< 0.5%`**, **Working Set `≤ 80MB`**, **Private Working Set `≤ 55MB`**. *(PoC-0 실측이 상한 초과 시 스택 재검토)*
- **통합 검증:** 7.3절 수동 테스트 매트릭스 **P0 항목 100% 통과**.

---

## 2. 용어집 (Glossary)

| 용어 | 정의 |
| :--- | :--- |
| **분할 프리셋 (Split Preset)** | 1/2, 1/3·2/3, 4분할 등 모니터 작업 영역을 유리수 비율로 등분하는 기본 배치 규칙 (총 13종). |
| **커스텀 존 (Custom Zone)** | 사용자가 위치(`X, Y`), 크기(`Width, Height`), 단위(`%` 또는 `DIP`), 우선순위(`Order`), 개별 단축키를 정의한 창 영역. |
| **레이아웃 (Layout, v1.2)** | 분할 프리셋 또는 커스텀 존을 하나의 화면 스냅 세트로 묶어 관리하는 상위 단위. |
| **작업 영역 (Work Area)** | 모니터 전체 해상도(`rcMonitor`)에서 작업 표시줄 등을 제외한 배치 가능 영역(`MONITORINFO.rcWork`). |
| **DIP (논리 픽셀)** | 96 DPI를 100% 기준으로 정의한 장치 독립 픽셀 (`물리 픽셀 = RoundAway(dip * monitorDpi / 96.0)`). |
| **대상 창 (Target Window)** | 단축키 호출 시 현재 포그라운드 활성 창(`GetForegroundWindow`의 루트 창), 드래그 시 사용자가 끌고 있는 창. |
| **대상 모니터 (Target Monitor)** | 단축키 호출 시 대상 창이 위치한 모니터(`MonitorFromWindow`), `Shift+드래그` 스냅 시 **마우스 커서가 위치한 모니터**(`MonitorFromPoint`). |

---

## 3. 버전별 범위 및 단계적 마일스톤 (Scope & Milestones)

| 구분 | Phase 0 (기술 PoC) | v1.0 (Core MVP) | v1.1 (비주얼 편집·인스톨러·고도화) | v1.2 (레이아웃 시스템) |
| :--- | :--- | :--- | :--- | :--- |
| **기본 분할 (키보드)** | PoC-1: 배치 정밀도·최대화 DWM·Hung 창·혼합 DPI 검증 | 13종 기본 분할 프리셋 키보드 제어 (`Win` 키 제외, 안전 보조키 규칙, IME 대응) | 최대화, 중앙 정렬, 직전 크기 Undo, 동일 단축키 사이클 | 레이아웃별 분할 프리셋 템플릿 통합 관리 |
| **커스텀 존 편집** | — | **A안:** 정밀 수치(`%`/`DIP`) + 실시간 미리보기 + `Order` 우선순위 + 개별 단축키 | **B안:** 전체화면 반투명 비주얼 드래그 에디터, 현재 활성 창 원클릭 캡처 | 분할 + 커스텀을 조합하는 복수 레이아웃 편집 |
| **마우스 스냅** | PoC-2: 리사이즈/AeroSnap 복원/혼합 DPI/Esc 취소/오버레이/PowerToys 실측 | **[베타] 표준 `Shift + 드래그` 커스텀 존 전용 스냅** (저수준 훅 미사용, 사전 워밍 오버레이) | 커스텀 타이틀바 2차 감지(PoC 통과 시), `Shift` 토글 모드, 가장 가까운 존 스냅, `Shift+Ctrl` 병합 스냅 | **`Shift + 드래그` 대상 선택권** (커스텀 전용 / 분할 포함 레이아웃), 빠른 레이아웃 전환 |
| **멀티 모니터 / DPI** | PoC-1/2에 혼합 DPI 포함 | 단축키(창 모니터), `Shift+드래그`(커서 모니터 — **교차 모니터 2단계 DPI 이동 경로**) | 이전/다음 모니터로 창 보내기 단축키 | 모니터별(가로/세로)·작업 모드별 레이아웃 지정 |
| **권한 / 배포 / 신뢰성** | PoC-0(메모리), PoC-3(양방향 ACL IPC, `TaskbarCreated`) | 포터블 배포, 일반 자동 실행(`HKCU Run`), 수동 관리자 재시작, 보호 경로 한정 관리자 자동 실행(`AdminTaskScheduler`), 원자적 저장 + 장기 스냅샷 3세대, PowerToys 정밀 안내 | 전용 인스톨러(`Program Files` 기본 설치 + 제거 시 정리), 창 간격(Gap)/여백, 제외 앱 목록, 설정 Export/Import, OSD 토스트 | 레이아웃별 개별 Gap, `schemaVersion` 자동 마이그레이션 |

---

## 4. v1.0 상세 기능 요구사항

### FR-01. 기본 분할 프리셋 & 키보드 단축키 제어
1. **제공 분할 프리셋 (총 13종 — 분수 기반 정의):**
   - **1/2 분할 (4종):** 좌 `(0/2~1/2)`, 우 `(1/2~2/2)`, 상 `(0/2~1/2)`, 하 `(1/2~2/2)`
   - **1/3 분할 계열 (5종):** 좌 1/3 `(0/3~1/3)`, 중앙 1/3 `(1/3~2/3)`, 우 1/3 `(2/3~3/3)`, 좌 2/3 `(0/3~2/3)`, 우 2/3 `(1/3~3/3)`
   - **쿼터뷰 4분할 (4종):** 좌상, 우상, 좌하, 우하 (`1/2 × 1/2`)
2. **적용 대상 창 및 대상 모니터:**
   - 단축키 입력 시 현재 포그라운드 활성 창(`GetForegroundWindow`의 루트 창)을 대상으로 하며, 해당 창이 위치한 모니터(`MonitorFromWindow`)의 작업 영역 기준으로 배치.
3. **안전한 단축키 조합 규칙 (`Win` 키 제외 + 오동작 조합 차단):**
   - **`Win` 키 차단:** 시스템 단축키 충돌 방지를 위해 `Win` 키 입력을 차단하고 안내 표시.
   - **보조키 최소 규칙 (일상 입력 보호):**
     - **문자(`A~Z`), 숫자(`0~9`), 기호, 방향키, 넘패드 등 일반 키:** 반드시 **보조키 2개 이상**(`Ctrl+Alt`, `Ctrl+Shift`, `Alt+Shift`, `Ctrl+Alt+Shift`)을 요구. *(이로써 `Shift+A` 대문자 차단, `Alt+F` 메뉴 가로채기, `Ctrl+C`/`Shift+Left` 편집 방해를 원천 방지.)*
     - **펑션키(`F1~F12`):** 보조키 1개 이상(`Ctrl`, `Alt`, `Shift` 중 1+) 허용.
   - **OS 예약 차단 목록 (확정 13종):** `Alt+Tab`, `Alt+Shift+Tab`, `Alt+F4`, `Alt+Esc`, `Alt+Space`, `Ctrl+Alt+Delete`, `Ctrl+Shift+Esc`, `Ctrl+Esc`, `PrintScreen`, `Pause`, `LWin`, `RWin`, `Apps`.
   - **초기 기본값 정책:** 최초 실행 시 기본값은 **미할당**으로 두고, 노트북·텐키리스 키보드에서도 NumLock 및 다국어 입력기 전환(`Alt+Shift`) 충돌 없이 동작하는 원클릭 추천 프리셋 세트 제공(예: 세트 A `Ctrl+Alt+문자(H/L/K/J, D/F/G, U/I/O/P)`, 세트 B `Ctrl+Alt+Shift+방향키 + D/F/G + U/I/J/K`). `Alt+Shift` 조합을 수동 등록할 경우 다국어 입력기 전환 주의 안내, NumPad 키 수동 등록 시 *"NumLock이 켜진 상태에서만 동작합니다"* 안내 표시.
   - **한국어 IME 대응:** 단축키 녹화 중 IME를 비활성화하고 WPF `ImeProcessedKey`/`SystemKey`를 정상 인식.
   - **충돌 표시:** Keytile 내부 중복은 저장 전 차단, OS `RegisterHotKey` 등록 실패 시 *"다른 앱 또는 Windows에서 이미 사용 중인 단축키입니다"* 경고 배지 표시(선점 앱 이름은 OS API 한계로 미표시).

---

### FR-02. 커스텀 존 관리 — A안 (정밀 수치 편집 + 실시간 미리보기)
1. **데이터 모델 (`CustomZone`):**
   - `Id`, `Name`, `Order` (사용자 지정 레이어 우선순위, 낮을수록 상위), `Unit` (`Percentage` | `Dip`), `X`, `Y`, `Width`, `Height` (최소 `5%` 또는 `120 DIP`), `Hotkey` (선택, FR-01 규칙 동일), `EnableDragSnap` (기본 `true`), `AccentColor`.
2. **A안 편집 UI:**
   - 좌측 목록: 추가 / 복제 / 삭제 / 위·아래 순서(`Order`) 이동.
   - 우측 패널: 수치 입력 + **전체 커스텀 존 윤곽선을 `Order` 순으로 함께 표시하는 실시간 축소 미리보기 캔버스(선택 존 강조 + 비선택 존 반투명 윤곽선)** + `DIP` 선택 시 기준 모니터 환산 물리 픽셀 병기 + 단위 전환 시 자동 환산 + 개별 단축키 녹화 + `Shift+드래그` 표시 토글.

---

### FR-03. [베타] `Shift + 드래그` 커스텀 존 전용 스냅
1. **표시 대상 및 대상 모니터:**
   - `EnableDragSnap == true`인 커스텀 존만 표시(기본 분할 미표시; v1.2에서 분할 포함 레이아웃 선택권 확장).
   - **대상 모니터는 마우스 커서가 위치한 모니터(`MonitorFromPoint`)**이며, 다른 DPI 모니터로 창을 끌어 커스텀 존에 드롭하는 시나리오가 v1.0 혼합 DPI 2단계 배치의 핵심 경로.
2. **리사이즈 구분, Esc 취소 및 `Shift` 해제 규칙:**
   - 저수준 훅 없이 표준 `SetWinEventHook(MOVESIZESTART/END)` + 드래그 중 폴링(`16ms`) 사용.
   - **리사이즈 vs 이동 구분:** `MOVESIZESTART` 시점의 마우스 왼쪽 버튼(`VK_LBUTTON`) 눌림 확인(키보드 `Alt+Space` 이동/리사이즈 제외) + 초기 `WM_NCHITTEST` 판별 + 드래그 중 **시간 제한 없는 연속 고정 변 리사이즈 패턴(대변 한쪽이 고정된 채 반대쪽 변만 연속 2틱 이상 변하는 패턴)** 감지로 `Top-Left` 모서리를 포함한 모든 리사이즈만 정확히 제외. **지연된 Aero Snap 복원 드래그, 최대화 창 끌어내기, 혼합 DPI 경계 이동 시의 1회성 크기 변화는 정상 이동으로 유지.**
   - **`Esc` 취소 차단:** 드래그 중 `Esc`를 누르거나 창이 시작 좌표로 복귀한 경우 스냅하지 않음.
   - **`Shift` 해제 및 경합 방지:** 드래그 도중 `Shift`를 떼면 오버레이가 즉시 숨겨지고 스냅이 취소됨. 단, 마우스 드롭과 `Shift` 해제가 거의 동시에 일어나는 이벤트 순서 오차를 흡수하기 위해 마지막 폴링(`≤ 50ms` 이내)의 래치 상태를 기준으로 확정 판정.
3. **겹치는 커스텀 존 우선 선택 규칙 (`Order` 실질 반영):**
   - 반개구간 `[Left, Right) × [Top, Bottom)` 기준 커서가 포함된 존이 2개 이상일 때:
     1. **완전 포함(Nested) 보호:** 한 존이 다른 존의 내부에 완전히 포함되어 있으면 내부(작은) 존을 우선 선택(큰 존에 가려 선택 불가한 데드존 방지).
     2. **부분 겹침·동등 존:** 사용자가 목록에서 지정한 **`Order` 값이 작은(상위) 존**을 1순위로 선택.
     3. 동률 시 중심점 거리 가까운 존 → `Id` 순.
4. **Windows 기본 Aero Snap 상호작용:**
   - 드롭 시 즉시 배치 후, `+120ms` 비동기 사후 검증에서 목표와 `> 1px` 어긋났으면 1회 보정 재시도. *(단, 그 사이 동일 창에 신규 단축키 배치나 새 드래그가 시작되면 `PlacementEpoch`으로 이전 사후 검증을 즉시 취소.)*

---

### FR-04. PowerToys FancyZones 충돌 감지 안내 (#5)
- **실행 시점:** 앱 시작 시 및 설정에서 `Shift+드래그` 베타 토글을 켤 때 1회 비동기 검사(상시 폴링 없음).
- **모드별 차등 안내:**
  - PowerToys 미실행 또는 `enabled.FancyZones == false`: 안내 미표시.
  - `enabled.FancyZones == true` & `fancyzones_shiftDrag == true`: 양쪽 모두 `Shift+드래그`가 직접 충돌 → **경고 팝업 표시** (`Keytile Shift+드래그 끄기` / `그대로 계속 사용` / `다시 표시하지 않음`).
  - `enabled.FancyZones == true` & `fancyzones_shiftDrag == false`: Shift 누르기 전 FancyZones 오버레이가 먼저 나타나는 시각적 간섭 가능 → **PoC-2에서 실제 PowerToys 동작 실측 후**, 기능 충돌 시 경고 팝업·시각 간섭만 있으면 설정 화면 정보성 배너로 최종 확정.

---

### FR-05. 트레이 상주, 권한 관리, 자동 실행 및 단일 인스턴스 (#2)
1. **트레이 상주 & 지연 생성:** 닫기(`X`) 시 `MainWindow`를 닫아 해제하고 필요 시 지연 생성. 관리자 실행 중 `explorer.exe` 재시작 시에도 트레이 아이콘 자동 복구.
2. **권한 정책 (동일 계정 Split-Token 환경 공식 지원):**
   - 기본 실행은 **일반 사용자 권한**.
   - 포터블 포함 모든 경로에서 **수동 "관리자 권한으로 재시작"** 지원(UAC 취소 시 기존 앱 유지).
   - *타 계정 관리자 자격 증명(Over-the-shoulder UAC)은 SID/`%AppData%` 분리로 v1.0 비지원.*
3. **자동 실행 정책 (포터블 vs 보호 경로 일관화):**
   - **일반 권한 자동 실행 (`CurrentUserRegistry`):** `HKCU\...\Run` 등록 — v1.0 포터블 기본 지원(P0).
   - **관리자 권한 자동 실행 (`AdminTaskScheduler`, `RunLevel = HighestAvailable`):** 권한 상승 취약점 차단을 위해 **`Program Files` 등 일반 사용자 쓰기 불가 보호 경로에 배치된 경우에만 활성화**(사용자가 보호 경로에 수동 배치하거나 v1.1 인스톨러 설치 시 사용 가능). 비보호 경로에서는 비활성화 및 사유 안내.
   - 모드 전환/해제 시 이전 방식 등록을 반드시 선행 정리하며, CLI `--cleanup-all-startup`으로 전체 정리 지원.
4. **단일 인스턴스 IPC:** `Mutex`와 `EventWaitHandle` **모두에 현재 사용자 SID ACL** 적용(관리자 선행 ↔ 일반 후행 양방향 지원).

---

## 5. 비기능 요구사항 요약 (상세 구현은 TRD 참조)

- **NFR-01 좌표/반올림:** 분할 프리셋(분수)·`Percentage`·`Dip` **모두 양 끝 경계 + `MidpointRounding.AwayFromZero`로 통일**하여 인접 틈/겹침 `0px` 보장. `Dip` 존도 소형 모니터 전환 시 화면 밖 이탈이 없도록 대상 모니터 작업 영역(`rcWork`) 내부로 크기·위치 클램핑.
- **NFR-02 정밀 배치 & Hung 방어:** 창별 격리 비동기 배치(`_inFlightByHwnd` 완료 전 동일 창 재진입 차단 + Hung 스레드 정상 슬롯 분리) + `IsHungAppWindow` 사전 차단 + `500ms` 타임아웃, 창별 DWM 인셋 실측, 최대화 창 `SetWindowPlacement`(`WS_EX_TOOLWINDOW` 분기) + 정밀 `SetWindowPos`, 혼합 DPI 2차 보정 + `PlacementEpoch` 취소 가능 `+120ms` 사후 검증(`> 1px` 시 1회 재시도), 최소 크기 초과 작업 영역 클램핑, 대상 창 모니터 범위 한정 전체화면 무시.
- **NFR-03 데이터 무결성:** `.tmp` + `Flush(true)` + `File.Replace` 원자적 저장, 종료/`WM_ENDSESSION` 즉시 플러시, 직전 복구본(`.bak.latest`) + **세션/10분 간격 장기 스냅샷 3세대(`.snapshot.1~3`)**, 의미 검증(`ConfigValidator`), 손상 원본 격리(`config.corrupted.<ts>.json`) + 복구 다이얼로그, `IConfigMigration`.

---

## 6. 설정 스키마 (`config.json`, `schemaVersion: 1`)

```json
{
  "schemaVersion": 1,
  "general": {
    "enableShiftDragSnapBeta": true,
    "startupMode": "None",
    "startMinimizedToTray": true,
    "suppressPowerToysWarning": false
  },
  "splitHotkeys": {
    "HalfLeft": { "modifiers": ["Control", "Alt"], "virtualKey": 72, "keyName": "H" },
    "HalfRight": null,
    "HalfTop": null,
    "HalfBottom": null,
    "ThirdLeft": null,
    "ThirdCenter": null,
    "ThirdRight": null,
    "TwoThirdsLeft": null,
    "TwoThirdsRight": null,
    "QuarterTopLeft": null,
    "QuarterTopRight": null,
    "QuarterBottomLeft": null,
    "QuarterBottomRight": null
  },
  "customZones": [
    {
      "id": "zone-center-focus",
      "name": "집중 작업창",
      "order": 0,
      "unit": "Percentage",
      "x": 15.0,
      "y": 5.0,
      "width": 70.0,
      "height": 90.0,
      "enableDragSnap": true,
      "accentColor": "#3B82F6",
      "hotkey": null
    }
  ]
}
```
> *`HotkeyBinding`은 Win32 `virtualKey`(정수 VK 코드)를 등록 단일 진실 원천으로, `keyName`을 표시 보조용으로 저장합니다. 최초 생성 시 모든 단축키는 `null`(미할당)이며 위 `HalfLeft`는 직렬화 포맷 예시입니다.*

---

## 7. Phase 0 PoC 및 v1.0 수락 기준

### 7.1 Phase 0 통합 PoC (단일 정의 — 상세 시나리오 및 Go/No-Go는 [TRD.md §4](TRD.md) 참조)
- **PoC-0:** 최소 WPF + 트레이 방식별 메모리 실측 (Hard Ceiling `Working Set ≤ 80MB`, `Private ≤ 55MB` 검증).
- **PoC-1:** `SetWindowPlacement` + 최대화 직후 DWM 실측 + 혼합 DPI + Hung 창 격리 + Windows Terminal 셀 증분 검증.
- **PoC-2:** 리사이즈 vs 이동(Aero Snap 복원·혼합 DPI 경계·최대화 드래그·Esc 취소) + Chrome 탭 분리/VS Code 실측 + 사전 워밍 오버레이 `≤ 50ms` + PowerToys `shiftDrag=false` 실측.
- **PoC-3:** 관리자 선행↔일반 후행 양방향 ACL Mutex/Event + UAC 취소 생존 + 관리자 상태 `explorer.exe` 재시작 트레이 복구.

### 7.2 v1.0 측정 가능 수락 기준
1. **배치 정밀도 (P0):** 1920×1080 및 3840×2160(150%)에서 연속 리사이즈 표준 앱 1/3 분할 인접 경계 오차 **`≤ 1px`** *(셀 증분 터미널 `≤ 1 cell`)*.
2. **응답 속도 (P0):** 초기 동기 배치 완료 **`≤ 100ms` (p95)**, 사전 워밍 오버레이 표시 **`≤ 50ms`**, Hung 창 시도 시 UI 멈춤 `0ms` 및 타 정상 창 단축키 정상 동작.
3. **리소스 (P0):** 트레이 유휴 **CPU `< 0.5%`**, **Working Set `≤ 80MB`**, **Private Working Set `≤ 55MB`**.
4. **단축키 안전성 (P0):** `Win` 키·단독 `Shift`/`Alt`+문자·확정 13종 예약 조합 100% 차단, 한국어 IME 활성 상태 녹화 100%.
5. **설정 안전성 (P0):** `config.json` 훼손 시 원본 격리 + 복구 다이얼로그, 10분/세션 장기 스냅샷 보존, 종료/`WM_ENDSESSION` 저장 유실 0건.
6. **권한/자동 실행 (P0/보안):**
   - **(P0 포터블):** `CurrentUserRegistry` ↔ `None` 전환 잔여물 0건, 수동 관리자 재시작(UAC 취소 시 생존 포함), 양방향 ACL 단일 인스턴스 100%, 관리자 실행 중 `explorer.exe` 재시작 트레이 복구 100%.
   - **(보안 검증):** 비보호 경로에서 `AdminTaskScheduler` 차단 100%, `Program Files` 보호 경로 배치 시 XML 등록·제거(`--cleanup-all-startup`) 100%.
7. **PowerToys 안내 (P0):** `enabled.FancyZones=false` 미표시, `shiftDrag=true` 경고 팝업 및 `다시 표시하지 않음` 영속 동작.

### 7.3 수동 통합 테스트 매트릭스 (v1.0)

| 테스트 대상 앱 | 키보드 분할(13종) | 최대화→분할 | 혼합 DPI 이동 (150%↔100%) | Shift+드래그 베타 스냅 | 비고 |
| :--- | :---: | :---: | :---: | :---: | :--- |
| 파일 탐색기 | **P0** | **P0** | **P0** | **P0** | Aero Snap 복원 드래그 포함 |
| 메모장 / 설정 (Win11) | **P0** | **P0** | **P0** | **P0** | WinUI 3 / UWP(`ApplicationFrameWindow`) |
| Chrome / Edge | **P0** | **P0** | **P0** | **P0** (창 이동) / P1 (탭 분리) | `+120ms` 비동기 DPI 검증 확인 |
| VS Code | **P0** | **P0** | **P0** | **P1** (PoC-2 결과에 따름) | Electron 커스텀 타이틀바 |
| Windows Terminal / conhost | **P0** | P1 | P1 | P1 | 문자 셀 증분 (`≤ 1 cell`) |
| Teams / Discord | P1 | P1 | P1 | P1 | 최소 크기 초과 클램핑 확인 |
| 작업 관리자 / 관리자 터미널 | **P0** (승격 시) | P1 | P1 | P1 | 일반 권한 시 무음 안전 무시 |
| 응답 없는(Hung) 테스트 창 | **P0** (격리/타 창 정상) | — | — | **P0** (비차단) | `IsHungAppWindow` + 500ms 쿨다운 |
| 전체화면 동영상 / 게임 | **P0** (대상 모니터만 무시) | — | — | **P0** (미발동) | 보조 모니터 게임 시 주 모니터 정상 |

---

## 8. 차기 버전 로드맵 (v1.1 & v1.2)

### 8.1 v1.1 — 비주얼 편집, 인스톨러, 편의성 및 드래그 고도화
1. **B안: 전체화면 반투명 비주얼 존 에디터** (드래그 생성/이동/8방향 리사이즈, A안 양방향 동기화).
2. **전용 인스톨러 (`Program Files\Keytile`) 및 코드 서명(Azure Trusted Signing 검토):** 제거 시 `--cleanup-all-startup` 자동 실행, `AdminTaskScheduler` 기본 사용 환경 제공.
3. **드래그 스냅 고도화 (PoC·서명 전제):** Chrome 탭 분리·커스텀 타이틀바 2차 감지(전용 스레드 훅 + 타임아웃 감시), `Shift` 탭 토글 모드, 가장 가까운 존 스냅, `Shift+Ctrl` 인접 존 병합 스냅.
4. **현재 활성 창 크기 원클릭 캡처**, **유틸 단축키(최대화/중앙/Undo/사이클)**, **이전·다음 모니터 이동 단축키**, **창 간격(Gap)/제외 앱 목록/설정 Export·Import/경량 OSD 토스트**.

### 8.2 v1.2 — 레이아웃 시스템 & `Shift + 드래그` 분할 스냅 선택권 확장
1. **복수 레이아웃(Layout) 세트 관리** (2/3/4분할 기본 템플릿 + 커스텀 레이아웃).
2. **`Shift + 드래그` 대상 선택권** (커스텀 전용 모드 ↔ 분할 포함 레이아웃 모드).
3. **모니터별(가로/세로)·작업 모드별 레이아웃 할당** 및 트레이·단축키 빠른 전환 *(드래그 중 휠/키 전환은 별도 PoC 통과 시 채택, 우클릭은 시스템 메뉴 충돌로 배제)*.
4. **`schemaVersion` 무손실 마이그레이션** (`customZones` → 기본 레이아웃).
