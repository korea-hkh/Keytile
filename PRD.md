# Keytile — 제품 요구사항 정의서 (PRD)

| 항목 | 내용 |
| :--- | :--- |
| **문서 개정** | Rev 4.0 (v1.3 현행 구현 기준 전면 현행화) |
| **최종 수정일** | 2026-12-22 |
| **현재 구현 버전** | **Keytile v1.3.0** (`schemaVersion: 3`) |
| **대응 기술/UI 문서** | [TRD.md](TRD.md) (Rev 4.0), [UI_SPEC.md](UI_SPEC.md) (Rev 2.0) |
| **지원 정책 (QA 범위)** | **Windows 11 x64** (현재 Microsoft 공식 지원 버전 — 기준 시점 25H2 이상에서 공식 QA 검증). 이전 Windows 11 빌드, Windows 10, ARM64는 Best-Effort(미보증). |
| **기술 스택** | C# / .NET 10 (`net10.0-windows`, WPF + Win32 P/Invoke, 앱 본체 외부 NuGet 의존성 없음) |
| **배포 모델** | 포터블 ZIP (`Framework-Dependent x64` 기본 / `Self-Contained x64` 선택) + **전용 Windows x64 인스톨러** (`installer/Keytile.iss`, `Program Files\Keytile` 설치 및 제거 시 `--cleanup-all-startup` 자동 실행) |

---

## 1. 제품 개요, 문제 정의 및 전략

### 1.1 문제 정의
Windows 11에는 기본 창 분할(`Win + 방향키` 1/2·1/4 분할, `Win + Z` Snap Layouts)과 **PowerToys FancyZones**가 존재하지만, 키보드 중심 파워유저에게 다음 공백이 남아 있습니다.
1. **Windows 11 기본 분할 / Snap Layouts:** 1/2·1/4 분할과 `Win + Z` 메뉴 접근은 가능하지만, **1/3·2/3 분할이나 임의의 커스텀 창 크기에 원하는 단축키를 1:1로 직접 할당**할 수 없고 `Win + Z`는 다단계 키 입력이 필요합니다.
2. **PowerToys FancyZones:** 커스텀 존과 `Win + 방향키` 순환 이동을 제공하지만, **특정 창 크기·위치에 개별 단축키를 직접 바인딩**하는 워크플로가 없으며 `Win` 키 중심 설계와 다기능 번들 구조로 인해 창 배치만 원하는 사용자에게 과도합니다.

### 1.2 타깃 사용자
- 단축키 기반의 1:1 키보드 창 분할 워크플로로 빠르게 창을 배치하려는 Windows 11 사용자.
- 개발자·문서 작업자·멀티태스킹 파워유저 등 단축키 한 번으로 1/2·1/3·4분할, 유틸/모니터 이동, 커스텀 지정 영역, 상황별·모니터별 스냅 레이아웃을 즉시 적용하려는 사용자.

### 1.3 핵심 차별점
1. **1:1 단축키 직접 바인딩:** 기본 분할 13종(1/2, 1/3·2/3, 4분할), 유틸·모니터 이동 5종, 지정 영역 및 레이아웃 전환 모두에 원하는 단축키를 직접 매핑하고 복수 단축키 프로필로 전환.
2. **단일 목적 경량 Windows 데스크톱 앱:** 외부 런타임 패키지나 다기능 번들 없이 창 배치에만 집중해, 트레이 유휴 메모리 `~31MB` 수준으로 엄격한 상한 내 유지.
3. **`Win` 키 충돌 배제 + 유연한 레이아웃 스냅 + 외부 충돌 사전 안내:** OS 시스템 단축키와 겹치는 `Win` 키를 원천 배제하고, `Shift + 드래그` 스냅에서 커스텀 지정 영역과 편집 가능한 2/3/4분할 템플릿·모니터별 레이아웃을 모두 지원하며 **PowerToys FancyZones** 및 **`WinHotKey`**와의 충돌을 자동 감지해 안내.

### 1.4 비목표 (Non-Goals)
- 자동 강제 타일링 윈도우 매니저(i3, GlazeWM, Komorebi 등) 대체.
- 시스템 모니터링·클립보드·오디오 제어 등 올인원 유틸리티화.
- macOS / Linux 크로스 플랫폼 지원 및 타 계정 자격 증명(Over-the-shoulder) UAC 승격 지원.
- 게임 오버레이 및 안티치트/보안 솔루션 우회.
- 유료 EV 코드 서명(향후 검토 항목).

### 1.5 성공 지표 및 실측 달성 현황 (v1.3 기준)
| 지표 | 목표 기준 (SLA) | v1.3 실측 결과 | 판정 |
| :--- | :--- | :--- | :---: |
| **초기 배치 완료 지연** | 단축키/드롭 → 동기 `SetWindowPos` 완료 **`≤ 100ms` (p95)** | **`5 ~ 8 ms`** (일반 `5ms`, 최대화 복원 `8ms`) | **PASS** |
| **배치 경계 정밀도** | 표준 앱 인접 분할 경계 오차 **`≤ 1px`** *(셀 증분 터미널 `≤ 1 cell`)* | **`0 px`** (1/3 분할 좌·중앙 경계 오차 `0px`) | **PASS** |
| **오버레이 / 스포트라이트 지연** | `Shift` 입력 → 사전 워밍 오버레이 표시 **`≤ 50ms`** | **`11 ~ 17 ms`** (스포트라이트 `14ms`) | **PASS** |
| **트레이 유휴 메모리 상한** | Working Set **`≤ 80MB`**, Private WS **`≤ 55MB`**, CPU `< 0.5%` | **WS `31.11 MB`**, **Private WS `31.41 MB`** | **PASS** |
| **자동화 단위 테스트** | 핵심 순수 로직·마이그레이션·감지기·업데이터 100% 통과 | **`114 / 114` 통과** (실패 0, 경고 0) | **PASS** |

---

## 2. 용어집 (Glossary)

| 용어 | 정의 |
| :--- | :--- |
| **분할 프리셋 (`SplitPreset`)** | 1/2, 1/3·2/3, 4분할 등 모니터 작업 영역을 유리수 분수로 등분하는 기본 배치 규칙 (총 13종). |
| **유틸리티 동작 (`UtilityAction`)** | 최대화/복원 토글, 화면 중앙 배치, 직전 크기 되돌리기(Undo), 이전/다음 모니터 이동 (총 5종). |
| **단축키 프로필 (`ShortcutProfile`)** | 기본 분할 13종과 유틸리티 5종의 단축키 조합을 이름별로 저장·전환하는 모음 (`설정 1`, 사용자 추가 프로필 등). |
| **지정 영역 (`CustomZone`)** | UI 명칭은 **지정 영역**, 코드 모델명은 `CustomZone`. 위치(`X, Y`), 크기(`Width, Height`), 단위(`%` 또는 `DIP`), 우선 영역 순서(`Order`), 개별 단축키, 스냅 포함 여부(`EnableDragSnap`), 선택적 정수 분수 템플릿 힌트(`TemplateSplitPresetId`)를 정의한 창 영역. |
| **레이아웃 세트 (`LayoutSet`)** | 여러 개의 지정 영역을 하나의 화면 배치판으로 묶어 관리하는 단위. 개별 이름, 전환 단축키(`SwitchHotkey`), 영역 목록을 가지며 모든 레이아웃은 잠금 없이 자유롭게 편집 가능. |
| **템플릿 (`LayoutTemplates`)** | 현재 레이아웃에 `기본 2분할`, `기본 3분할`, `기본 4분할` 구성을 1클릭으로 채워 넣는 빠른 구성 도구. 크기를 직접 수정하기 전까지는 정확한 정수 분수 0px 분할과 `창 간격(Gap)`을 유지하며, 수정 즉시 사용자 좌표로 전환. |
| **스냅 기능 (`Snap`)** | 창을 마우스로 끌면서 `Shift` 키(누르고 있기 또는 한 번 눌러 켜기)로 활성 레이아웃 오버레이를 띄우고 드롭 시 맞춰주는 기능. |
| **작업 영역 (`WorkArea`)** | 모니터 전체 해상도(`rcMonitor`)에서 작업 표시줄 등을 제외한 배치 가능 영역(`MONITORINFO.rcWork`). |
| **DIP (논리 픽셀)** | 96 DPI를 100% 기준으로 정의한 장치 독립 픽셀 (`물리 픽셀 = RoundAway(dip * monitorDpi / 96.0)`). |
| **대상 창 (`Target Window`)** | 단축키 호출 시 현재 포그라운드 활성 창(`GetForegroundWindow`의 루트 창, 단축키 녹화 중이 아닌 `Keytile` 설정 창 자신 포함), 드래그 시 사용자가 끌고 있는 창. |
| **대상 모니터 (`Target Monitor`)** | 단축키 호출 시 대상 창이 위치한 모니터(`MonitorFromWindow`), `Shift+드래그` 스냅 시 **마우스 커서가 위치한 모니터**(`MonitorFromPoint`). |

---

## 3. 버전별 구현 완료 현황 (v1.0 ~ v1.3)

| 구분 | v1.0 (Core MVP) ✅ | v1.1 (비주얼 편집) ✅ | v1.2 / v1.2.1 (키보드·UI·편의성·인스톨러) ✅ | v1.3 (레이아웃 시스템·WinHotKey) ✅ |
| :--- | :--- | :--- | :--- | :--- |
| **키보드 분할 & 유틸** | 13종 분할 프리셋(`Win` 제외, 2+ 보조키, 13종 OS 예약 차단, 한국어 IME 녹화) | — | 5종 유틸(최대화 토글·중앙·Undo·이전/다음 모니터), 동일 분할 사이클, 단축키 복수 프로필(드롭다운 추가·더블클릭 이름 변경·삭제 확인), `MainWindow` 자체 분할 지원 | 레이아웃 전환 단축키(`SwitchHotkey`), 교차 레이아웃 영역 단축키 재사용 허용 |
| **지정 영역 & 레이아웃** | **A안:** 수치(`%`/`DIP`), 클릭 미리보기, 드래그 순서 변경(`Delete` 삭제), 개별 단축키 | **미리보기 내 드래그·8방향 크기 조절 + 실시간 화면 스포트라이트**, **B안:** 전체화면 반투명 비주얼 에디터, **열린 창 원클릭 캡처** | 화면 미리보기 실제 모니터 종횡비 잠금(세로 창 축소 시 찌그러짐 방지) | **복수 레이아웃 세트 관리**, **편집 가능한 기본 2/3/4분할 템플릿**, **하단 `대상 모니터`(`모든 모니터 (기본)` + 개별 모니터 진입 설정)** |
| **스냅 기능 (`Shift+드래그`)** | 표준 `SetWinEventHook` + `16ms` 폴링, 고정 변 리사이즈 판별, Esc 취소, `≤ 50ms` 래치, `1×1` 사전 워밍 오버레이 | `SpotlightCutout` 모드 확장(`MainWindow` 바로 아래 Z-order) | `Shift` 누르기/한 번 탭 토글, 빈 공간 가장 가까운 영역 스냅, `Shift+Ctrl` 인접 영역 병합 스냅 | **모니터별 레이아웃 자동 전환 ↔ 현재 선택 고정**, 기본 2/3/4분할 템플릿 정확 분수 + `Gap` 스냅 |
| **외부 충돌 감지 & 테마** | PowerToys FancyZones `shiftDrag` 구분 감지 및 경고 팝업 | — | Windows 시스템/라이트/다크 실시간 테마, 창 간격(`Gap`)·화면 여백(`Margin`) 슬라이더, 비주얼 제외 앱 선택기(네이티브 아이콘·한글 초성 검색), 경량 OSD 토스트, `?` 툴팁 통일 | **`WinHotKey` `config.json` 읽기 전용 정밀 충돌 감지**(실행 무관·항목명 표시·경고 팝업·녹화 실시간 경고·상단 배너·ON/OFF 토글) |
| **설정·권한·배포** | 포터블 ZIP, 원자적 저장 + `.bak.latest` + 3세대 장기 스냅샷, 손상 격리·복구, User-SID ACL 단일 인스턴스, 보호 경로 Task COM API | — | 설정 JSON 내보내기/가져오기, `schemaVersion: 1 → 2`, Inno Setup x64 인스톨러(`installer/Keytile.iss`) + 릴리스 스크립트 | **`schemaVersion: 2 → 3`** 무손실 마이그레이션, 트레이 팝업 **레이아웃 세트 빠른 순환 전환** |

---

## 4. 현행 기능 요구사항 (v1.3 기준)

### FR-01. 기본 분할 프리셋, 유틸리티 & 복수 단축키 프로필
1. **기본 분할 프리셋 (총 13종 — 정수 분수 기반):**
   - **1/2 분할 (4종):** 좌 `(0/2~1/2)`, 우 `(1/2~2/2)`, 상 `(0/2~1/2)`, 하 `(1/2~2/2)` — 기본값 `Alt + Shift + ← / → / ↑ / ↓`
   - **1/3 분할 (3종):** 좌 1/3 `(0/3~1/3)`, 중앙 1/3 `(1/3~2/3)`, 우 1/3 `(2/3~3/3)` — 기본값 `Ctrl + Alt + ← / ↓ / →`
   - **2/3 분할 (2종):** 좌 2/3 `(0/3~2/3)`, 우 2/3 `(1/3~3/3)` — 기본값 `Ctrl + Alt + A / S`
   - **쿼터뷰 4분할 (4종):** 좌상, 우상, 좌하, 우하 (`1/2 × 1/2`) — 기본값 `Ctrl + Alt + U / I / J / K`
2. **유틸리티 및 멀티 모니터 단축키 (총 5종, 기본 미지정):**
   - `최대화 / 복원 토글`, `화면 중앙 배치`, `직전 크기 되돌리기 (Undo)`, `이전 모니터로 이동`(비율 유지 비례 변환), `다음 모니터로 이동`.
   - **동일 분할 단축키 반복 사이클 (`EnableSplitCycle`, 기본 ON):** `2.5초` 이내 동일 방향 분할 키 반복 입력 시 `1/2 → 1/3 → 2/3 → 1/2` 등 연관 비율 순환.
3. **복수 단축키 프로필 (`ShortcutProfile`):**
   - `기본 분할` 탭 우상단 고정 폭 드롭다운(`ProfileCombo`, 최대 `180 DIP`)에서 프로필 전환, 하단 `+ 새 설정 추가`로 생성, 드롭다운 **더블클릭으로 인라인 이름 변경**, `설정 삭제`(`다시 알리지 않음` 확인 팝업 포함) 지원.
   - `일반 설정` 하단에서 현재 프로필 기준 **`기본값 복원`** 및 **`초기화`**(확인 팝업 포함) 제공.
4. **안전한 단축키 규칙 & 한국어 IME 대응:**
   - `Win` 키 전면 차단, 확정 OS 예약 조합 **13종** 차단(`Alt+Tab`, `Alt+Shift+Tab`, `Alt+F4`, `Alt+Esc`, `Alt+Space`, `Ctrl+Alt+Delete`, `Ctrl+Shift+Esc`, `Ctrl+Esc`, `PrintScreen`, `Pause`, `LWin`, `RWin`, `Apps`).
   - 일반 키(문자·숫자·기호·방향키·넘패드)는 **보조키 2개 이상** 필수, `F1~F12`는 보조키 1개 이상 허용.
   - 단축키 녹화 중 IME 비활성화 및 `ImeProcessedKey`/`SystemKey` 추출; `Esc` 취소, `Backspace`/`Delete` 해제.
   - 단축키 녹화 중이 아닐 때는 `Keytile` 설정 창 자신도 단축키 분할 대상으로 허용.
   - 오류·충돌 배너는 스크롤 영역 위 상단 영역에 고정되어 최하단 유틸리티 단축키 편집 시에도 항상 노출.

---

### FR-02. 복수 레이아웃 세트, 편집 가능한 템플릿 & 비주얼 지정 영역 설정
1. **복수 레이아웃 세트 (`LayoutSet`):**
   - `레이아웃 · 영역` 탭 우상단 고정 폭 드롭다운(`LayoutCombo`, `180 DIP`)에서 커스텀 레이아웃 목록과 `+ 새 레이아웃 추가` 제공. 드롭다운 **더블클릭으로 이름 변경**, 우측 **`삭제`** 버튼으로 확인 후 삭제(최소 1개 유지, 이름 길이에 관계없이 삭제 버튼 위치 고정).
   - 각 레이아웃은 미리보기 헤더 우측의 **`전환 단축키`** 녹화기로 전역 전환 단축키(`SwitchHotkey`)를 지정할 수 있으며, 호출 시 즉시 활성 레이아웃 전환 및 OSD 표시.
2. **편집 가능한 기본 분할 템플릿 (`템플릿` 드롭다운):**
   - 툴바 좌측에서 **`직접 설정` / `기본 2분할` / `기본 3분할` / `기본 4분할`** 선택 가능.
   - 기본 2/3/4분할 선택 시 현재 레이아웃에 2/3/4개의 편집 가능한 영역을 즉시 채우며, **읽기 전용 잠금 없이** 이름·크기·위치·단위·단축키·순서·스냅 여부·추가/복제/삭제를 모두 자유롭게 수정 가능.
   - 각 템플릿 영역은 사용자가 좌표를 직접 변경하기 전까지 `TemplateSplitPresetId`를 유지해 정수 분수 0px 분할과 `WindowGapPx`를 그대로 반영하고, 드래그·수치·단위 수정 순간 자동으로 일반 지정 영역 좌표로 전환.
3. **모니터별 스냅 설정 (`대상 모니터`, 하단 `복제` 버튼 옆):**
   - 기본 선택값은 **`모든 모니터 (기본)`**으로, 연결된 모든 모니터에 공통 적용되는 레이아웃을 관리.
   - 드롭다운에서 개별 모니터(`모니터 1 · ... (가로)` / `모니터 2 · ... (세로)`)로 들어가면 해당 모니터의 실제 종횡비 미리보기와 전용 스냅 레이아웃이 표시되며, 그 상태에서 레이아웃을 선택·추가하면 해당 모니터 전용으로 자동 지정(`공통 따름` 버튼으로 즉시 원복 가능).
4. **3가지 지정 영역 편집 방식 (A안 + 실시간 스포트라이트 + B안 + 창 캡처):**
   - **A안 수치 & 미리보기 편집:** 실제 모니터 종횡비가 유지되는 `화면 미리보기` 내에서 영역 클릭 선택·드래그 이동·8방향 모서리/변 크기 조절(`Shift` 자석 정렬, `Esc` 취소). 조작하는 동안 실제 모니터 화면을 어둡게 덮고 설정 영역만 밝게 비추는 **실시간 스포트라이트 컷아웃**(`MainWindow` 바로 아래 Z-order) 표시. 우측 1열 목록에서 드래그(`⋮⋮`)로 `우선 영역 순서` 변경, 카드 더블클릭으로 `영역 이름` 즉시 편집 및 `Delete` 키 즉시 삭제.
   - **B안 전체화면 비주얼 에디터 (`화면에서 편집`):** 대상 모니터 전체화면 반투명 오버레이에서 빈 공간 드래그로 새 영역 생성, 이동, 8방향 크기 조절, 자석 가이드(`Alt`로 일시 해제), `Enter` 적용 / `Esc` 취소.
   - **열린 창 원클릭 캡처 (`창 캡처`):** 실행 중인 외부 창 목록에서 선택해 현재 DWM 보이는 프레임을 즉시 새 지정 영역으로 저장.

---

### FR-03. 스냅 기능 (`Shift + 드래그`)
1. **표시 대상 및 대상 모니터:**
   - **대상 모니터는 마우스 커서가 위치한 모니터(`MonitorFromPoint`)**이며, 커서가 다른 모니터로 넘어가면 즉시 해당 모니터에 매핑된 레이아웃(`모니터별 레이아웃` 모드) 또는 현재 고정 레이아웃(`현재 선택 고정` 모드)의 활성 스냅 영역(`EnableDragSnap == true`)으로 오버레이가 실시간 전환됨.
2. **활성화 방식 & UX 옵션 (`일반 설정`에서 스냅 OFF 시 하위 옵션 자동 접힘, `베타` 배지 제거):**
   - **스냅 대상:** `모니터별 레이아웃`(기본) ↔ `현재 선택 고정`.
   - **Shift 키 사용 방식:** `누르고 있기` (`HoldShift`, 기본) ↔ `한 번 눌러 켜기` (`ToggleShiftTap`).
   - **한 줄 보조 스냅 옵션:** `빈 공간 → 가까운 영역 스냅` (`SnapToNearestZone`) · `Ctrl + 드래그 인접 영역 병합` (`EnableAdjacentZoneMerge`, 기본 ON).
   - *(UI 단순화 방침: `레이아웃 · 지정 영역` 탭 내부 및 `스냅 옵션`·`앱 테마`·`제외 앱 목록`의 시각적 `?` 배지를 모두 제거하여 화면 밀도를 정리하고, 각 항목의 동작 명세는 본 PRD·TRD 문서 및 개별 컨트롤 기본 호버 툴팁에 유지.)*
3. **리사이즈 판별, Esc 취소, 겹침 우선순위 & Aero Snap 대응:**
   - 저수준 전역 훅 없이 `SetWinEventHook(MOVESIZESTART/END)` + 드래그 중 `16ms` 폴링만 사용.
   - `VK_LBUTTON` 검증 + `WM_NCHITTEST` + **시간 제한 없는 연속 고정 변(`_anchoredResizeTicks >= 2`) 판별**(DPI 전환 틱 면제)로 리사이즈만 정확히 제외하고 Aero Snap 복원·최대화 끌어내기·혼합 DPI 경계 이동은 정상 유지.
   - `Esc` 입력 또는 시작 좌표 복귀(`±1px`) 시 취소; 드롭 확정 시 `≤ 50ms` 래치 상태 적용.
   - 겹침 우선순위: 반개구간 `[L,R)×[T,B)` → 완전 포함 내부 영역 보호 → `Order` 오름차순 → 중심점 거리 → `Id`.
   - 드롭 후 `+120ms` 비동기 사후 검증(`PlacementEpoch` 취소 가능, `> 1px` 시 1회 보정).

---

### FR-04. 외부 앱 충돌 감지 (PowerToys FancyZones & `WinHotKey`)
1. **PowerToys FancyZones 스냅 충돌 감지 (`PowerToysDetector`):**
   - 앱 시작 시 및 스냅 토글 ON 시 1회 비동기 검사(상시 폴링 없음).
   - `PowerToys` 미실행 또는 `enabled.FancyZones == false`: 안내 미표시.
   - `fancyzones_shiftDrag == true`: 경고 팝업(`PowerToysWarningDialog`, `다시 표시하지 않음` · `Keytile 스냅 기능 끄기` · `그대로 계속 사용`).
   - `fancyzones_shiftDrag == false`: `일반 설정` 내 정보성 배너(`VisualInterferenceOnly`) 표시.
2. **`WinHotKey` 단축키 충돌 감지 (`WinHotKeyConflictDetector`):**
   - `%AppData%\WinHotKey\config.json` 및 MSIX 가상화 로밍 경로(`%LocalAppData%\Packages\*WinHotKey*\LocalCache\Roaming\WinHotKey\config.json`)를 읽기 전용(`FileShare.ReadWrite`)으로 스캔.
   - **`WinHotKey` 실행 여부와 무관하게** 활성 항목(`enabled != false`, `Win` 키 조합 제외)과 Keytile의 기본 분할·유틸리티·활성 레이아웃 지정 영역·레이아웃 전환 단축키 전체를 교차 검사.
   - **다층 안내:**
     1. 앱 시작 / 프로필 전환 / 설정 가져오기 시 충돌이 있으면 **`WinHotKeyWarningDialog`** 경고 팝업 표시(항목별 키·Keytile 대상·WinHotKey 항목명 표시, `다시 표시하지 않음`, `단축키 변경하러 가기`).
     2. 단축키 녹화 중 `WinHotKey`와 겹치는 키 입력 시 즉시 경고 안내 표시.
     3. `기본 분할` 상단 실시간 충돌 배너(`상세 보기`) 및 충돌 버튼 `⚠` 배지·정확한 WinHotKey 항목명 툴팁 표시.
     4. `일반 설정`에서 연동 상태(`연동됨 (N개 단축키)` / `미설치`), `충돌 확인 (N건)` 버튼 및 ON/OFF 토글 제공. *(미설치 환경에서는 무음 통과.)*

---

### FR-05. 테마, 화면 배치 여백, 제외 앱, OSD, 트레이, 권한, 자동 실행 및 백업
1. **앱 테마 (`ThemePreference`):** `시스템 따름`(Windows 11 레지스트리 `AppsUseLightTheme` 실시간 연동) / `라이트` / `다크`.
2. **창 간격(`WindowGapPx`, 0~32px) & 화면 여백(`ScreenMarginPx`, 0~32px):** 2px 단위 슬라이더 조절. 분할 프리셋과 템플릿 영역의 인접 경계에 정확한 간격 반영, 화면 외곽 여백 반영.
3. **배치 알림 OSD (`EnableOsdToast`, 기본 ON):** 클릭 투과 경량 토스트 창으로 배치된 분할명·지정 영역명·프로필/레이아웃 전환명 표시.
4. **제외 앱 목록 (`ExcludedProcessNames`):** `+ 프로그램 추가` 클릭 시 시각적 앱 선택기(`AppPickerDialog`)에서 설치된 앱(레지스트리·시작 메뉴 `.lnk`·실행 중 창)을 **실제 Windows 아이콘 + 한글 초성 검색(예: `ㄱㅅㄱ` → 계산기)**으로 추가하며, 등록된 칩에도 앱 아이콘·표시 이름 표시. 등록된 앱에서는 단축키와 스냅이 모두 무시됨.
5. **트레이 상주 & 팝업 메뉴 (`TrayPopupWindow`):**
   - 최초/수동 실행 시 `MainWindow` 즉시 표시(`--minimized` 자동 시작 시에만 트레이 시작). 창 닫기(`X`) 시 `MainWindow` 해제 후 유휴 메모리 정리.
   - 트레이 팝업(`264 DIP`, 바깥 클릭 즉시 닫힘): `Keytile v1.3` + `일반/관리자 모드` 배지, `설정 열기`, `스냅 기능` 토글, **`레이아웃 세트` 빠른 순환 전환**(2개 이상 시), **`단축키 프로필` 빠른 순환 전환**(2개 이상 시), `Keytile 종료`.
6. **권한 정책, 자동 실행 및 단일 인스턴스:**
   - 기본 일반 권한 실행, `일반 설정`에서 수동 **`관리자 모드로 재시작`**(UAC 취소 시 기존 프로세스 생존).
   - 자동 실행 3종: `자동 시작 안 함` / `일반 모드` (`HKCU\...\Run`, `--minimized`) / `관리자 모드` (`Task Scheduler 2.0 COM API`, `Program Files` 보호 경로 설치 시에만 활성화). 모드 전환 시 이전 등록 자동 정리, 제거 시 `--cleanup-all-startup`으로 전체 정리.
   - `Local\` `Mutex` + `EventWaitHandle` 양방향 현재 사용자 SID ACL 적용(관리자 선행 ↔ 일반 후행 지원; 타 계정 UAC는 비지원).
7. **설정 내보내기 / 가져오기:** JSON 파일로 백업·복원(가져오기 시 대상 PC의 `StartupMode`는 보존하고 `V1→V2→V3` 마이그레이션 및 의미 정규화 자동 수행).
8. **GitHub Releases 자동 업데이트 (`UpdateService`, `UpdateAvailableDialog`):**
   - `https://api.github.com/repos/korea-hkh/Keytile/releases/latest`를 조회해 시작 시 자동 확인(토글 ON/OFF, 기본 ON) 및 `일반 설정`의 **`지금 업데이트 확인`** 수동 확인 지원.
   - 새 버전 감지 시 알림 팝업(버전 비교·릴리스 노트·**지금 업데이트**·**이 버전 건너뛰기**·**릴리스 페이지**)을 표시하며, 사용자 승인 시에만 다운로드 시작.
   - GitHub 공식 HTTPS 도메인 화이트리스트 + `SHA256SUMS.txt` 무결성 검증(불일치·누락 시 실행 차단)을 통과한 경우에만 설치판(`Setup.exe /SILENT /KEYTILE_RELAUNCH` 자동 덮어쓰기 후 일반 권한 재실행) 또는 포터블판(Zip-Slip 차단 압축 해제·파일 교체 후 재실행)을 적용.
   - `.github/workflows/release.yml`로 `v*.*.*` 태그 푸시 시 테스트 → Self-Contained ZIP · Inno Setup `.exe` · `SHA256SUMS.txt` 자동 릴리스 업로드.

---

## 5. 비기능 요구사항 요약 (상세 구현은 [TRD.md](TRD.md) 참조)

- **NFR-01 좌표/반올림:** 분할 프리셋(분수)·템플릿 영역·`Percentage`·`Dip` 모두 양 끝 경계 + `MidpointRounding.AwayFromZero`로 통일해 인접 틈/겹침 `0px` 보장. `Dip` 존도 소형 모니터 전환 시 `rcWork` 내부로 크기·위치 클램핑.
- **NFR-02 정밀 배치 & Hung 방어:** 창별 격리 비동기 배치(`_inFlightByHwnd` 비누적 + Hung 슬롯 분리) + `IsHungAppWindow` 사전 차단 + `500ms` 타임아웃, 창별 DWM 인셋 실측, 최대화 창 `SetWindowPlacement`(`WS_EX_TOOLWINDOW` 분기) + 정밀 `SetWindowPos`, 혼합 DPI 2차 보정 + `PlacementEpoch` 취소 가능 `+120ms` 사후 검증(`> 1px` 시 1회 재시도), 최소 크기 초과 작업 영역 클램핑, 대상 창 모니터 범위 한정 전체화면 무시.
- **NFR-03 데이터 무결성:** `.tmp` + `Flush(true)` + `File.Replace` 원자적 저장, 종료/`WM_ENDSESSION` 즉시 플러시, 직전 복구본(`.bak.latest`) + **세션/10분 간격 장기 스냅샷 3세대(`.snapshot.1~3`)**, 의미 검증(`ConfigValidator`), 손상 원본 격리(`config.corrupted.<ts>.json`) + 복구 다이얼로그, 무손실 마이그레이션 체인(`V1→V2→V3`).

---

## 6. 현행 설정 스키마 (`config.json`, `schemaVersion: 3`)

```json
{
  "schemaVersion": 3,
  "general": {
    "enableShiftDragSnapBeta": true,
    "startupMode": "None",
    "hasDismissedQuickStart": false,
    "suppressPowerToysWarning": false,
    "suppressProfileDeleteWarning": false,
    "theme": "System",
    "windowGapPx": 0,
    "screenMarginPx": 0,
    "enableOsdToast": true,
    "enableSplitCycle": true,
    "snapMode": "HoldShift",
    "snapToNearestZone": false,
    "enableAdjacentZoneMerge": true,
    "excludedProcessNames": [],
    "snapTarget": "PerMonitorLayout",
    "enableWinHotKeyConflictCheck": true,
    "suppressWinHotKeyWarning": false,
    "suppressLayoutDeleteWarning": false,
    "enableAutoUpdateCheck": true,
    "skippedUpdateVersion": null
  },
  "activeProfileId": "profile-default",
  "shortcutProfiles": [
    {
      "id": "profile-default",
      "name": "설정 1",
      "splitHotkeys": {
        "HalfLeft": { "modifiers": ["Alt", "Shift"], "virtualKey": 37, "keyName": "Left" },
        "HalfRight": { "modifiers": ["Alt", "Shift"], "virtualKey": 39, "keyName": "Right" },
        "HalfTop": { "modifiers": ["Alt", "Shift"], "virtualKey": 38, "keyName": "Up" },
        "HalfBottom": { "modifiers": ["Alt", "Shift"], "virtualKey": 40, "keyName": "Down" },
        "ThirdLeft": { "modifiers": ["Control", "Alt"], "virtualKey": 37, "keyName": "Left" },
        "ThirdCenter": { "modifiers": ["Control", "Alt"], "virtualKey": 40, "keyName": "Down" },
        "ThirdRight": { "modifiers": ["Control", "Alt"], "virtualKey": 39, "keyName": "Right" },
        "TwoThirdsLeft": { "modifiers": ["Control", "Alt"], "virtualKey": 65, "keyName": "A" },
        "TwoThirdsRight": { "modifiers": ["Control", "Alt"], "virtualKey": 83, "keyName": "S" },
        "QuarterTopLeft": { "modifiers": ["Control", "Alt"], "virtualKey": 85, "keyName": "U" },
        "QuarterTopRight": { "modifiers": ["Control", "Alt"], "virtualKey": 73, "keyName": "I" },
        "QuarterBottomLeft": { "modifiers": ["Control", "Alt"], "virtualKey": 74, "keyName": "J" },
        "QuarterBottomRight": { "modifiers": ["Control", "Alt"], "virtualKey": 75, "keyName": "K" }
      },
      "utilityHotkeys": {
        "MaximizeToggle": null,
        "CenterWindow": null,
        "UndoPlacement": null,
        "MoveToPreviousMonitor": null,
        "MoveToNextMonitor": null
      }
    }
  ],
  "activeLayoutId": "layout-default",
  "layoutSets": [
    {
      "id": "layout-default",
      "name": "내 지정 영역",
      "switchHotkey": null,
      "zones": [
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
          "accentColor": "#0066CC",
          "hotkey": null
        }
      ]
    }
  ],
  "monitorLayoutBindings": {},
  "builtInTemplateHotkeys": {}
}
```
> - *하위 호환을 위해 `splitHotkeys`와 `customZones` 미러 필드가 함께 동기화되며, `schemaVersion: 1` 또는 `2` 설정 파일을 읽으면 `ConfigMigrationV1ToV2 → ConfigMigrationV2ToV3` 파이프라인을 통해 무손실 자동 업그레이드됩니다.*
> - *템플릿(`기본 2/3/4분할`)으로 생성된 영역은 사용자가 좌표를 수동 변경하기 전까지 선택 필드 `templateSplitPresetId`를 유지해 정확한 정수 분수 0px 분할을 보장합니다.*

---

## 7. 검증 기준 및 실측 결과

### 7.1 자동화 & 실기 PoC 검증 결과 (v1.3)
- **자동화 단위 테스트 (`tests/Keytile.Tests`, xUnit):** **`92 / 92` 통과** (실패 0, Release 경고 0).
- **실기 PoC 검증 (`Keytile.exe --poc-verify`):**
  - **PoC-0 (메모리·오버레이):** 설정 창 3회 열기/닫기 후 유휴 Working Set **`31.11 MB`** (`≤ 80 MB`), Private WS **`31.41 MB`** (`≤ 55 MB`), 오버레이 확장 **`11~17 ms`** / 스포트라이트 **`14 ms`** (`≤ 50 ms`) — **PASS**.
  - **PoC-1 (배치 정밀도·속도):** 일반 배치 **`5 ms`**, 최대화 복원 배치 **`8 ms`** (`≤ 100 ms`), DWM 실측 `7,0,7,7`, 1/3 분할 인접 경계 오차 **`0 px`** — **PASS**.
  - **PoC-3 (권한·IPC·트레이):** User-SID ACL Mutex/Event 양방향 신호, `TaskbarCreated` UIPI 허용, 포터블 경로 관리자 자동 실행 차단 — **PASS**.

### 7.2 수동 통합 테스트 매트릭스

| 테스트 대상 앱 | 키보드 분할·유틸 | 최대화→분할 | 혼합 DPI 이동 (150%↔100%) | Shift+드래그 스냅 (모니터별/템플릿) | 비고 |
| :--- | :---: | :---: | :---: | :---: | :--- |
| 파일 탐색기 | **P0** | **P0** | **P0** | **P0** | Aero Snap 복원 드래그 포함 |
| 메모장 / 설정 (Win11) | **P0** | **P0** | **P0** | **P0** | WinUI 3 / UWP(`ApplicationFrameWindow`) |
| Chrome / Edge | **P0** | **P0** | **P0** | **P0** (창 이동) / P1 (탭 분리) | `+120ms` 비동기 DPI 검증 확인 |
| VS Code | **P0** | **P0** | **P0** | **P1** | Electron 커스텀 타이틀바 |
| Windows Terminal / conhost | **P0** | P1 | P1 | P1 | 문자 셀 증분 (`≤ 1 cell`) |
| Teams / Discord | P1 | P1 | P1 | P1 | 최소 크기 초과 클램핑 확인 |
| 작업 관리자 / 관리자 터미널 | **P0** (승격 시) | P1 | P1 | P1 | 일반 권한 시 무음 안전 무시 |
| 응답 없는(Hung) 테스트 창 | **P0** (격리/타 창 정상) | — | — | **P0** (비차단) | `IsHungAppWindow` + 500ms 쿨다운 |
| 전체화면 동영상 / 게임 | **P0** (대상 모니터만 무시) | — | — | **P0** (미발동) | 보조 모니터 게임 시 주 모니터 정상 |

---

## 8. 향후 확장 후보 (v1.4+ 백로그)
- 레이아웃별 개별 창 간격(`Gap`)·화면 여백(`Margin`) 오버라이드.
- 코드 서명 인증서 적용 및 GitHub Releases 기반 선택적 업데이트 알림.
- 드래그 중 키보드/휠 레이아웃 순환 전환 및 커스텀 타이틀바(Electron/Chrome 탭 분리) 보조 감지 PoC 검토.
