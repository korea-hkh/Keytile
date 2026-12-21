# Keytile — 기술 요구사항 및 아키텍처 설계서 (TRD)

| 항목 | 내용 |
| :--- | :--- |
| **문서 개정** | Rev 3.3 (UI 명칭 '지정 영역'·'스냅 기능' 통일 및 v1.1 스포트라이트 설계 반영) |
| **최종 수정일** | 2026-12-21 |
| **기준 문서** | [PRD.md](PRD.md) (Rev 3.3), [UI_SPEC.md](UI_SPEC.md) (Rev 1.0) |
| **지원 정책 (QA 범위)** | **Windows 11 x64** (현재 Microsoft 공식 지원 버전 — 기준 시점 25H2 이상에서 공식 QA 검증). 이전 Windows 11 빌드, Windows 10, ARM64는 Best-Effort(미보증). |
| **런타임 / 프레임워크** | .NET 10 (`net10.0-windows`, WPF, C# 13/14, `<Nullable>enable</Nullable>`) |
| **배포 모델 (v1.0)** | 포터블 ZIP — 기본 **Framework-Dependent x64** (.NET 10 Desktop Runtime 필요) + 선택 **Self-Contained x64** (WPF 미트리밍 용량 명시). *(전용 인스톨러는 v1.1)* |
| **외부 패키지 의존성** | 앱 본체 **없음** (순수 .NET 10 BCL + Win32 P/Invoke), 테스트 프로젝트만 `xUnit` |

---

## 1. 요구사항 추적성 (PRD Rev 3.3 → TRD Rev 3.3)

| PRD 항목 | 확정 설계 요약 | TRD 구현 모듈 |
| :--- | :--- | :--- |
| FR-01 (13종 분할, `Win` 금지, 2+ 보조키) | 확정 기본 단축키 13종(`Alt+Shift+방향키`, `Ctrl+Alt+←/↓/→`, `A/S`, `U/I/J/K`) + 첫 실행 10초 체험 배너, 대상 창=`GetForegroundWindow` 루트, 대상 모니터=`MonitorFromWindow`, `virtualKey` 직렬화 | `HotkeyService`, `HotkeyValidator`, `HotkeyRecorderControl` |
| FR-02 (A안 지정 영역 설정) | UI 명칭 `지정 영역`(코드 모델 `CustomZone`), `AwayFromZero` 양 끝 경계 환산(DIP 0px 틈 + 소형 모니터 클램핑), 상단 1줄(`지정 영역 설정 ?` + `+ 영역 추가`), 좌(대형 미리보기+세부 설정)/우(1열 드래그 순서 변경+`Delete` 삭제), 하단 `[복제] [삭제]` | `LayoutMath`, `MainWindow` |
| FR-03 (스냅 기능 베타) | 대상 모니터=`MonitorFromPoint`(혼합 DPI 2단계 진입 경로), `VK_LBUTTON` 검증 + 시간 제한 없는 연속 고정 변 리사이즈 판별, Esc 취소, `≤ 50ms` 래치, `1×1` 유휴 사전 워밍 오버레이 *(v1.1 실시간 스포트라이트 컷아웃 모드로 확장 예정)* | `DragSnapService`, `DragSnapStateMachine`, `SnapOverlayManager` |
| FR-04 (PowerToys 감지) | 시작·토글 ON 1회 검사, `shiftDrag=true` 경고 팝업, `shiftDrag=false`는 PoC-2 실측 후 배너/경고 확정 | `PowerToysDetector` |
| FR-05 (초기 실행/트레이/권한/자동실행/IPC) | 최초/수동 실행 시 `MainWindow` 즉시 표시(`--minimized`만 트레이 시작), 사이드바 숫자 배지 제거·좌하단 `일반/관리자 모드` + `스냅 기능` 토글, `TaskbarCreated` UIPI 허용, WPF Deactivated 팝업 트레이 메뉴(`설정 열기`·`스냅 기능 토글`·`종료`), 양방향 User-SID ACL Mutex+Event, 보호 경로 + Task Scheduler COM API 등록, `--cleanup-all-startup` CLI 라우터 | `TrayIconService`, `SingleInstanceService`, `StartupService` |
| NFR-01~03 (배치/Hung/무결성) | `_inFlightByHwnd` 비누적 격리 + `PlacementEpoch` 취소 가능 `+120ms` `> 1px` 재검증, `SetWindowPlacement`(`WS_EX_TOOLWINDOW` 분기)+`SetWindowPos`, `.bak.latest` + 10분/세션 장기 스냅샷 3세대 | `PlacementDispatcher`, `WindowPlacementPlanner`, `WindowManagerService`, `ConfigService` |

---

## 2. 시스템 아키텍처 및 스레딩 모델

```mermaid
flowchart TD
    App["App Host (ShutdownMode=OnExplicitShutdown)"] --> CLI["CLI Router (--wait-pid, --apply-startup-admin, --cleanup-startup-admin, --cleanup-all-startup)"]
    App --> Single["SingleInstanceService (User-SID ACL Mutex + Event)"]
    App --> MsgWin["Hidden Top-Level MessageWindow (ChangeWindowMessageFilterEx)"]
    App --> Config["ConfigService (Atomic + Latest Bak + 3-Gen Snapshots + Validator)"]
    App --> Startup["StartupService (HKCU Run / Protected-Path Task COM API)"]
    App --> PT["PowerToysDetector (Startup & Toggle Check)"]

    MsgWin -->|"WM_HOTKEY (Foreground HWND)"| Hotkey["HotkeyService (MOD_NOREPEAT)"]
    MsgWin -->|"WM_TRAY / TaskbarCreated"| Tray["TrayIconService (Shell_NotifyIconW + WPF Deactivated Popup)"]

    Hotkey --> Dispatch["PlacementDispatcher (In-Flight HWND Guard + PlacementEpoch + Hung Isolation)"]
    Drag["DragSnapService (SetWinEventHook + 16ms Poll)"] --> SM["DragSnapStateMachine (Pure Logic, Unit-Tested)"]
    SM --> OverlayMgr["SnapOverlayManager (1x1 Pre-Warmed Per-Monitor Overlays)"]
    SM --> Dispatch

    Dispatch --> Planner["WindowPlacementPlanner (Pure Logic, Unit-Tested)"]
    Dispatch --> WinMgr["WindowManagerService (DWM + Placement + >1px Verify)"]
    WinMgr --> Filter["WindowFilterService (Scoped Fullscreen + UWP/WinUI)"]
    WinMgr --> Mon["MonitorService (Live Query, Zero Stale Cache)"]
    Planner --> Math["LayoutMath (AwayFromZero Edges + Nested/Order HitTest)"]

    Tray -->|"Lazy Create / Close-to-Dispose"| MainWin["MainWindow (WPF Settings UI)"]
```

### 스레딩 및 비차단 규칙
- **UI 스레드 (STA):** `MessageWindow`, `RegisterHotKey`, `SetWinEventHook(WINEVENT_OUTOFCONTEXT)`, 드래그 전용 `DispatcherTimer(16ms)`, WPF UI.
  - 타 프로세스 창 대상 동기 `SetWindowPos` / `SetWindowPlacement` 호출 금지.
  - 런타임 동기 파일 I/O 금지 *(예외: 콜드 스타트 시 UI 루프 진입 전 최초 1회 `ConfigService.Load()` 및 앱 종료/`WM_ENDSESSION` 시 최종 `FlushSync()`)*.
- **배치 격리 디스패처 (`PlacementDispatcher` — ThreadPool 격리 + 스레드 누적 차단):**
  - `_inFlightByHwnd` 딕셔너리로 각 `hwnd`의 실행 중 상태를 추적한다. **이전 배치 호출이 실제 종료되기 전에는 쿨다운이 지나더라도 동일 `hwnd`에 대해 새 스레드를 절대 생성하지 않고 즉시 `TargetHung`을 반환**해 블로킹 스레드 누적을 0건으로 차단한다.
  - 정상 창 배치와 타임아웃(`500ms`)된 Hung 스레드의 슬롯을 분리해, Hung 창이 여러 번 발생하더라도 다른 정상 창의 단축키 슬롯이 고갈되지 않도록 보장한다.
  - 각 `hwnd`마다 단조 증가 **`PlacementEpoch` (`CancellationTokenSource`)**를 관리해, 동일 `hwnd`에 새 단축키 배치나 `MOVESIZESTART`가 들어오면 진행 대기 중인 이전 `+120ms` 사후 검증을 즉시 취소한다.
- **IPC 대기 스레드 (MTA, Background):** `SingleInstanceService`의 `WaitHandle.WaitAny([showEvent, shutdownEvent])`.
- **백그라운드 I/O (`Task.Run`):** `ConfigService` 디바운스 저장(`SemaphoreSlim(1,1)`), `PowerToysDetector`, `StartupService` Task Scheduler COM 호출.

---

## 3. 핵심 컴포넌트 상세 기술 명세

### 3.1 메시지 창, 트레이 아이콘 및 메모리 상한 (`MessageWindow`, `TrayIconService`)
1. **Top-Level Hidden Window + `TaskbarCreated` UIPI 허용:**
   - `HwndSource`(`WS_POPUP`, `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`) 생성 직후 `ChangeWindowMessageFilterEx(msgHwnd, wmTaskbarCreated, MSGFLT_ALLOW, 0)` 호출로 관리자 실행 시에도 `explorer.exe` 재시작 트레이 복구 보장.
2. **초기 실행, 트레이 팝업 메뉴 & 메모리 상한 (Hard Ceiling):**
   - **초기 창 표시 규칙:** `--minimized` 인수(Windows 자동 시작)가 없는 최초/수동 실행 시에는 `MainWindow`를 즉시 표시한다. 창 닫기(`X`) 시 `Close()` + 참조 해제로 리소스를 반환하고 트레이에 상주한다.
   - 숨겨진 `0×0` `HwndSource`에 WPF `ContextMenu`를 붙이면 바깥 클릭 시 메뉴가 안 닫히는 WPF 고질 버그가 있으므로, **`Shell_NotifyIconW` + 초경량 WPF 팝업 `Window`(`WindowStyle=None, Topmost=True, ShowInTaskbar=False`, `Deactivated` 이벤트 시 즉시 `Close()`)**를 기본 채택한다. 메뉴 항목은 **`설정 열기`**, **`스냅 기능` 토글 스위치**, **`Keytile 종료`** 3가지로 단순화한다(`관리자 모드로 재시작` 제외).
   - **유휴 메모리 상한 (설정 창 닫힘, Windows 11 라이트 단일 테마):** Working Set **`≤ 80MB`**, Private Working Set **`≤ 55MB`**.
   - **PoC-0 판정 기준:**
     - `Shell_NotifyIconW + WPF Deactivated 팝업 Window` vs `UseWindowsForms NotifyIcon` 실측 비교에서 바깥 클릭 닫힘·토글 스위치 표현·메모리 차이(`≤ 8MB`)를 기준으로 확정.
     - WPF 유휴 Private Working Set이 `55MB` 초과(또는 Working Set `80MB` 초과) 시 스택/프로세스 분리(경량 트레이 호스트 + 설정 창 분리) 재검토 트리거.

---

### 3.2 모니터 조회 (`MonitorService`) — 무캐시 실시간 조회
- 배치 시 `MonitorFromWindow` / `MonitorFromPoint` + `GetMonitorInfoW` + `GetDpiForMonitor`를 실시간 호출(`< 0.1ms`)해 작업 표시줄 이동(`SPI_SETWORKAREA`)·DPI 변경 시 낡은 `WorkArea` 캐시 버그를 원천 제거.
- `WM_DISPLAYCHANGE`, `WM_SETTINGCHANGE (SPI_SETWORKAREA)`, `WM_DPICHANGED` 수신 시에만 `SnapOverlayManager`와 열린 설정 창의 모니터 목록을 갱신.

---

### 3.3 좌표 수학 & 히트테스트 (`LayoutMath` — 순수 함수)

1. **전 수식 `MidpointRounding.AwayFromZero` + 양 끝 경계 환산 통일:**
   ```csharp
   private static int RoundAway(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);
   ```
   - **분할 프리셋(분수):** `left = work.Left + RoundAway(work.Width * (double)colStart / colCount)`, `right = work.Left + RoundAway(work.Width * (double)colEnd / colCount)` (상하 동일).
   - **`Percentage`:** `left = work.Left + RoundAway(work.Width * x / 100.0)`, `right = work.Left + RoundAway(work.Width * (x + w) / 100.0)` (상하 동일, `work` 클램핑).
   - **`Dip` (96 DPI 논리 픽셀 — 인접 0px 틈 + 소형 모니터 이탈 방지):**
     - 1차 양 끝 경계 환산: `left = work.Left + RoundAway(x * scaleX)`, **`right = work.Left + RoundAway((x + w) * scaleX)`**, `width = Math.Max(RoundAway(120 * scaleX), right - left)` (상하 동일).
     - 소형 모니터 클램핑: `width = Math.Min(width, work.Width)`, `height = Math.Min(height, work.Height)`, `left = Math.Clamp(left, work.Left, work.Right - width)`, `top = Math.Clamp(top, work.Top, work.Bottom - height)`.
     - 이로써 작업 영역 내부에 들어오는 인접 `Dip` 존(`x=0, w=500`과 `x=500, w=500`)은 125%/150% 스케일에서도 동일한 경계 픽셀을 공유하며, 4K용 큰 `Dip` 존을 FHD 모니터에서 호출해도 화면 밖으로 이탈하지 않는다.
2. **반개구간 히트테스트 & `Order` 실질 반영 규칙 (`ResolveHitZone`):**
   - `PixelRect.Contains(int x, int y)` = `x >= Left && x < Right && y >= Top && y < Bottom` (반개구간 `[L, R) × [T, B)`).
   - **완전 포함(Nested) 정의:** `StrictlyContains(B, A)` = `B.Left <= A.Left && B.Top <= A.Top && B.Right >= A.Right && B.Bottom >= A.Bottom && B != A` (한 변을 공유하며 내부에 포함된 경우도 포함으로 판정).
   - 커서를 포함하는 활성 존 후보군 `H`에서:
     1. **완전 포함(Nested) 내부 존 우선:** `∃ A ∈ H`에 대해 `StrictlyContains(B, A)`인 외부 존 `B`를 제외(최소 포함 집합 `H_inner` 유지 — 동일 사각형끼리는 상호 제외하지 않음).
     2. **`H_inner` 내에서 사용자 지정 `Order` 오름차순 1순위 적용** (부분 겹침·동등 존에서 UI 목록 순서 변경이 즉각 반영됨).
     3. 동률 시 중심점 거리 제곱 오름차순 → `Id` Ordinal 오름차순.
3. **최소/최대 크기 사후 클램핑 (`PlanPostClamp`):**
   - 최소 크기 초과(우/하단 경계 이탈) → 작업 영역 내부로 좌/상단 시프트 클램핑(`Left >= work.Left`, `Top >= work.Top`).
   - 최대 크기 제한(`MaxTrackSize`로 목표보다 작게 배치됨) → 목표 좌상단 유지, `ConstrainedByApp` 기록.

---

### 3.4 창 필터링 & 모니터 범위 한정 전체화면 (`WindowFilterService`)
- `IsManageableWindow(hwnd)`: `IsWindow`, `IsWindowVisible`, `GetAncestor(GA_ROOT) == hwnd`, 자사 PID 제외, 셸 클래스(`Progman`, `WorkerW`, `Shell_TrayWnd` 등) 제외, `DWMWA_CLOAKED == 0`, `WS_CHILD` 제외, `(exStyle & WS_EX_TOOLWINDOW) != 0 && (style & WS_THICKFRAME) == 0` 제외; 허용 조건은 `WS_THICKFRAME` 또는 `ApplicationFrameWindow`(UWP) 또는 `WS_MAXIMIZEBOX` 보유 Top-Level WinUI 3 창.
- `IsWindowFullscreen(hwnd, monitor)`: 대상 `hwnd` 자체가 `monitor.MonitorBounds`를 덮으면서 보더리스 스타일(`WS_CAPTION | WS_THICKFRAME` 없음)이거나 포그라운드 `QUNS_RUNNING_D3D_FULL_SCREEN`일 때만 `true`.

---

### 3.5 정밀 창 배치 파이프라인 (`PlacementDispatcher`, `WindowPlacementPlanner`, `WindowManagerService`)

#### 대상 창 & 대상 모니터 결정 규칙
- **단축키 호출:** `hwnd = GetAncestor(GetForegroundWindow(), GA_ROOT)`, `targetMonitor = MonitorService.FromWindow(hwnd)`.
- **`Shift + 드래그` 스냅:** `hwnd = draggedHwnd`, `targetMonitor = MonitorService.FromPoint(cursorPos)` *(교차 모니터 드롭 시 혼합 DPI 2단계 경로 진입)*.

#### 배치 실행 단계 (`PlacementDispatcher` 격리 실행)
1. **Epoch 갱신 및 Hung 사전 검사:** 대상 `hwnd`의 `PlacementEpoch`를 증가시켜 기존 `+120ms` 사후 검증을 즉시 취소한다. `_inFlightByHwnd.ContainsKey(hwnd)`이거나 `IsHungAppWindow(hwnd) == true`이면 즉시 `TargetHung` 반환.
2. **필터·전체화면·현재 모니터 실시간 조회.**
3. **최대화/최소화 복원 (`SetWindowPlacement`, `WS_EX_TOOLWINDOW` 분기):**
   - `GetWindowPlacement(hwnd, ref wp)`가 `SW_SHOWMAXIMIZED` 또는 `SW_SHOWMINIMIZED`일 때:
     - `(exStyle & WS_EX_TOOLWINDOW) == 0` → `rcNormalPosition`을 **작업 공간 좌표**로 변환(`targetVisible - primaryWorkOffset`).
     - `(exStyle & WS_EX_TOOLWINDOW) != 0` → **화면 절대 좌표** 그대로 사용.
     - `wp.showCmd = SW_SHOWNORMAL`, `SetWindowPlacement`로 1차 복원(이전 엉뚱한 복원 위치 튐 억제). *(※ 최대화 창은 복원 1회 + 직후 DWM 정밀 `SetWindowPos` 1회로 총 2단계이며, 일반 창은 `SetWindowPos` 1회로 완료.)*
4. **DWM 인셋 창별 실측 + 1차 `SetWindowPos`:**
   - `GetWindowRect` vs `DWMWA_EXTENDED_FRAME_BOUNDS` 차이 실측(`0..64px` 검증, 실패 시 `0` 폴백).
   - `SetWindowPos(hwnd, 0, outerX, outerY, outerW, outerH, SWP_NOZORDER | SWP_NOACTIVATE)`. `ERROR_ACCESS_DENIED (5)` 시 안전 종료(`AccessDenied`).
5. **즉시 2차 보정 (혼합 DPI 교차 이동 또는 최대화 복원 직후):**
   - `wasMaximized || currentMonitor.DpiX != targetMonitor.DpiX`이면 DWM 인셋 재실측 후 오차 `> 0px` 시 `SetWindowPos` 1회 재적용.
   - **→ 여기까지가 `≤ 100ms (p95)` 초기 배치 완료 SLA 측정 구간.**
6. **최소 크기 초과 사후 클램핑:** `LayoutMath.PlanPostClamp` 오프셋 비영 시 `SWP_NOSIZE` 최종 정렬.
7. **비동기 사후 안정화 검증 (`+120ms` 후, 교차 DPI 이동 또는 드래그 스냅 시):**
   - Chrome 비동기 `WM_DPICHANGED` 또는 OS Aero Snap 후행 개입 대응.
   - `120ms` 후 **캡처된 `epoch == currentEpoch(hwnd)`(그 사이 신규 단축키 배치·새 드래그 없음)**이고 대상 창이 유효·비Hung 상태이며, 실제 보이는 사각형과 목표(클램핑 반영)의 오차가 **`> 1px`**이면(앱 최소/최대 크기 고정 제약 제외) DWM 재실측 후 **정확히 1회만** 보정 재적용.

---

### 3.6 전역 단축키, 안전 조합 검증 & IME 녹화 (`HotkeyService`, `HotkeyValidator`, `HotkeyRecorderControl`)

- **등록 API:** `RegisterHotKey(msgHwnd, id, fsModifiers | MOD_NOREPEAT, virtualKey)`.
- **직렬화 포맷 (`HotkeyBinding`):**
  ```csharp
  public sealed record HotkeyBinding(
      IReadOnlyList<HotkeyModifier> Modifiers, // Control, Alt, Shift (Win 불가)
      int VirtualKey,                          // Win32 VK 코드 (등록 단일 진실 원천)
      string KeyName);                         // UI 표시용
  ```
- **조합 안전 검증 (`HotkeyValidator`):**
  - `Win` 포함 금지, 보조키 없음 금지, 보조키 단독 키 금지.
  - **확정 예약 차단 13종:** `Alt+Tab`, `Alt+Shift+Tab`, `Alt+F4`, `Alt+Esc`, `Alt+Space`, `Ctrl+Alt+Delete`, `Ctrl+Shift+Esc`, `Ctrl+Esc`, `PrintScreen`, `Pause`, `LWin`, `RWin`, `Apps`.
  - **일상 입력 보호 규칙:** `F1~F12`는 보조키 1개 이상 허용; **그 외 모든 일반 키(문자/숫자/기호/방향키/넘패드)는 보조키 2개 이상(`Ctrl+Alt`, `Ctrl+Shift`, `Alt+Shift`, `Ctrl+Alt+Shift`) 필수.**
- **한국어 IME 대응:** `InputMethod.SetIsInputMethodEnabled(this, false)` + `PreviewKeyDown`에서 `Key.System → SystemKey`, `Key.ImeProcessed → ImeProcessedKey` 추출 → `KeyInterop.VirtualKeyFromKey`.

---

### 3.7 [v1.0 베타] `Shift + 드래그` 상태 머신 & 사전 워밍 오버레이 (`DragSnapService`, `DragSnapStateMachine`, `SnapOverlayManager`)

#### 1) 시간 제한 없는 고정 변 리사이즈 판별 알고리즘 (Aero Snap 복원 & 혼합 DPI·Top-Left 리사이즈 정확 구분)
1. **`MOVESIZESTART` 시점 진입 가드:**
   - 먼저 `PlacementDispatcher.InvalidateEpoch(hwnd)`로 대기 중인 사후 검증을 취소한다.
   - `(GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0`이면 키보드 이동/리사이즈(`Alt+Space → M/S`)이므로 즉시 무시한다.
   - `SendMessageTimeoutW(hwnd, WM_NCHITTEST, 30ms)`가 테두리 코드(`HTLEFT=10..HTBOTTOMRIGHT=17`)이면 즉시 무시한다.
2. **폴링(`16ms`) 중 Anchoring-Edge 연속 리사이즈 감지 (임의의 `250ms` 제한 제거):**
   - 매 폴링마다 `(curRect, curMonitorDpi)`를 이전 틱 `(prevRect, prevMonitorDpi)`와 비교한다.
   - **DPI 전환 면제:** `curMonitorDpi != prevMonitorDpi`인 틱은 DPI 스케일링으로 인한 크기 변화이므로 연속 리사이즈 카운터를 초기화하고 기준 스냅샷만 갱신한다.
   - **고정 변(Anchoring-Edge) 연속 카운터:** 크기가 변한 일반 틱에서 **대변 한 쌍 중 한 변은 고정(`Δ == 0`)되고 반대쪽 변만 변하는 조건**(`(ΔL == 0 && ΔR != 0) || (ΔR == 0 && ΔL != 0) || (ΔT == 0 && ΔB != 0) || (ΔB == 0 && ΔT != 0)`)이 성립하면 `_anchoredResizeTicks++`, 크기가 변하지 않는 평행 이동 틱이면 `_anchoredResizeTicks = 0`으로 리셋한다.
   - **`_anchoredResizeTicks >= 2`이면 리사이즈 확정** → 즉시 `Cancelled` 전이 및 오버레이 숨김.
     - `Top-Left` 모서리 리사이즈: `Right`/`Bottom`이 고정된 채 2틱 이상 연속 변화 → **정확 차단**.
     - 최대화 / Aero Snap 복원(0.5초 이상 멈칫한 뒤 끌어내려도): 1회성 크기 점프 직후 다음 틱부터 평행 이동(`ΔW==0, ΔH==0`)으로 카운터 리셋 → **정상 이동 유지**.

#### 2) Esc 취소 & `≤ 50ms` Shift 래치
- 폴링 중 `VK_ESCAPE` 감지 시 즉시 `Cancelled` 전이 및 오버레이 숨김.
- `MOVESIZEEND` 시점에서 (1) `_escapeCancelled == true`이거나, (2) `GetAsyncKeyState(VK_ESCAPE)` 감지되거나, (3) `endRect`가 `initialRect`와 `±1px` 이내 동일(원위치 복귀)하면 스냅 거부.
- 확정 판정은 `MOVESIZEEND` 시점 재조회가 아닌 **마지막 유효 폴링(`now - lastPollTime <= 50ms`)에서 래치된 `_latchedShiftDown`과 `_latchedHitZone`**을 사용.

#### 3) `1×1` 유휴 사전 워밍 모니터별 오버레이 (`SnapOverlayManager`)
- 4K 다중 모니터에서 `AllowsTransparency="True"` 전체화면 백버퍼(~33MB/모니터)가 유휴 메모리를 점유하지 않도록, 유휴 사전 워밍(`ApplicationIdle`) 시 각 `HMonitor` 전용 `SnapOverlayWindow`를 **`1×1` 픽셀 크기(백버퍼 4바이트, 비표시)**로 `Hwnd`와 WPF 렌더 파이프라인만 초기화한다.
- `Shift` 활성화 시 `SetWindowPos`로 해당 모니터 `WorkArea`로 확장 + `OnRender` + `ShowWindow(SW_SHOWNOACTIVATE)`로 `≤ 50ms` 표시를 달성하고, **`Hide()` 시 즉시 `1×1`로 축소**해 유휴 백버퍼 메모리를 반환한다.
- *(v1.1 확장 대비)* `SnapOverlayWindow`의 렌더 모드를 `ZonesOverlay`(v1.0 스냅용)와 `SpotlightCutout`(v1.1 미리보기 드래그 시 `CombinedGeometry.Exclude`로 선택 영역만 밝게 뚫고 `SetWindowPos(..., mainWindowHwnd, ...)`로 `MainWindow` 바로 아래 레이어에 표시)로 분리할 수 있게 설계한다.

---

### 3.8 PowerToys FancyZones 감지 (`PowerToysDetector`)
- **호출 시점:** 앱 시작 시 1회 + 사용자가 `enableShiftDragSnapBeta`를 ON으로 켤 때 1회 (상시 폴링 없음).
- **판정:**
  1. `PowerToys` / `PowerToys.FancyZones` 프로세스 미실행 → `NoConflict`.
  2. `%LocalAppData%\Microsoft\PowerToys\settings.json`에서 `enabled.FancyZones == false` → `NoConflict`.
  3. `enabled.FancyZones == true`일 때 `%LocalAppData%\Microsoft\PowerToys\FancyZones\settings.json`의 `properties.fancyzones_shiftDrag.value` 확인:
     - `true` → `DirectShiftDragConflict` (**경고 팝업 표시**).
     - `false` → `VisualInterferenceOnly` (**PoC-2에서 실제 PowerToys 최신 버전 실측 후** 기능 충돌이 없으면 설정 내 비차단 정보 배너로, 실제 스냅 충돌이 확인되면 경고 팝업으로 확정).
  4. JSON 파싱 실패 시 PowerToys 실행 중이면 `PotentialConflictFallback` 안내.

---

### 3.9 단일 인스턴스, 권한 보안 경계 및 자동 실행 (`SingleInstanceService`, `StartupService`)

1. **CLI 유지보수 라우터 (`Program.Main` 최상단 — 단일 인스턴스 검사 전 실행):**
   - `--apply-startup-admin`: 보호 경로 재검증 후 `Keytile_AutoStart` XML 임포트 → 종료 코드 `0/비0` 반환 후 즉시 종료.
   - `--cleanup-startup-admin`: `Keytile_AutoStart` 작업 삭제 → 종료 코드 반환 후 즉시 종료.
   - `--cleanup-all-startup`: `HKCU\...\Run` 값 삭제 + `Keytile_AutoStart` 존재 시 삭제(일반 권한이면 UAC 헬퍼 1회) → 즉시 종료.
   - `--wait-pid <pid>`: 기존 프로세스 종료를 최대 `3,000ms` 대기 후 정상 기동 진행.
2. **양방향 User-SID ACL Mutex + Event (`SingleInstanceService`):**
   - `Local\Keytile_SingleInstance_Mutex_v1` (`MutexSecurity`)과 `Local\Keytile_ShowSettings_Event_v1` (`EventWaitHandleSecurity`) **모두에 현재 사용자 SID(`WindowsIdentity.GetCurrent().User`) 권한을 대칭 부여**한다.
   - 동일 계정 Split-Token 환경(관리자 선행↔일반 후행) 양방향 공식 지원. *(타 계정 UAC 승격은 SID/`%AppData%` 분리로 비지원 명시.)*
3. **안전한 UAC 재시작 순서:**
   - `Process.Start(runas, "--wait-pid <pid> --show-settings")` 실행 → `Win32Exception(1223)`(사용자 취소) 시 기존 앱 그대로 유지 → **`Process.Start` 성공 확인 후에만** `ConfigService.FlushSync()` 및 `Shutdown()`.
4. **보호 경로 검증 + Task Scheduler 2.0 COM API 직접 등록 (`StartupService`):**
   - `AdminTaskScheduler` (`RunLevel = HighestAvailable`)는 `exePath`가 `Program Files` 또는 `Program Files (x86)` 하위이면서 일반 사용자 쓰기 권한(`WriteData`/`Modify`)이 없는 ACL일 때만 허용. 포터블 비보호 경로에서는 차단 및 안내.
   - `%TEMP%` 임시 XML 파일의 TOCTOU 변조 위험과 `schtasks.exe` 콘솔 창 깜빡임을 제거하기 위해 **Task Scheduler 2.0 COM API(`Schedule.Service` / `ITaskFolder.RegisterTask`)로 메모리에서 XML 문자열을 직접 등록·삭제**한다. *(COM 폴백이 불가피한 경우에만 `Administrators`/`SYSTEM` 전용 ACL 디렉터리에 임시 XML 생성 후 `schtasks.exe` 종료 코드 `0` 판정.)*
   - 모드 전환 시 항상 이전 등록(레지스트리 또는 스케줄러)을 선행 제거.

---

### 3.10 설정 저장, 장기 스냅샷 3세대 및 의미 검증 (`ConfigService`)
- **파일 구성 (`%AppData%\Keytile\`):**
  - `config.json` (본 파일), `config.json.tmp` (원자적 기록용)
  - `config.bak.latest.json` (직전 원자적 교체본 — 크래시 직전 복구)
  - `config.snapshot.1~3.json` (**장기 정상 스냅샷 3세대** — 앱 정상 로드 직후 세션당 1회 또는 직전 스냅샷 후 **최소 10분 경과 + 내용 해시 변경 시**에만 로테이션)
  - `config.corrupted.<yyyyMMdd-HHmmss>.json` (손상 원본 보존)
- **종료 플러시:** `App.OnExit` 및 `WM_QUERYENDSESSION`/`WM_ENDSESSION` 수신 시 디바운스 취소 후 `FlushSync()` 즉시 완료.
- **의미 검증 (`ConfigValidator`):** 역직렬화 후 음수/0 크기, 범위 초과(`%`), 중복 `Zone.Id`, 잘못된 색상 Hex, 규칙 위반 `Hotkey`(Win 키/단독 보조키/예약 조합)를 안전 정규화 및 경고 기록.
- **복구 탐색 순서:** `config.bak.latest.json` → `snapshot.1` → `snapshot.2` → `snapshot.3` 중 가장 최신 유효 파일 제안.

---

## 4. Phase 0 통합 PoC 명세 (단일 진실 원천 + Go/No-Go 기준)

| PoC ID | 검증 대상 및 시나리오 | 통과 기준 (Go) | 실패 시 대응 (No-Go / Fallback) |
| :--- | :--- | :--- | :--- |
| **PoC-0** | **메모리 실측 & 트레이 메뉴 비교:** 최소 WPF 앱 + (A) `Shell_NotifyIconW + WPF Deactivated 팝업 Window` vs (B) `UseWindowsForms NotifyIcon` + 바깥 클릭 닫힘 확인 + 설정 창 3회 열기/닫기 + `1×1` 사전 워밍 오버레이(확장→축소 후 포함) 유휴 측정 | 유휴 **Working Set `≤ 80MB`**, **Private Working Set `≤ 55MB`**, 바깥 클릭 메뉴 닫힘 100%, 오버레이 숨김 후 백버퍼 메모리 회수 확인 | `55MB / 80MB` 초과 시 오버레이 지연 생성 조정 또는 경량 트레이 호스트 + 설정 창 별도 프로세스 분리 검토 |
| **PoC-1** | **배치 정밀도·최대화 DWM·Hung 격리·혼합 DPI:** 탐색기·메모장(WinUI 3)·Chrome·Windows Terminal(셀 증분)·최소 크기 앱·의도적 Hung 창 대상 최대화 직후 DWM 실측, 1/3 분할, 150%↔100% 이동 + `+120ms` `>1px` 재검증 | 표준 앱 경계 오차 `≤ 1px`, 초기 배치 `≤ 100ms`, 셀 증분 `≤ 1 cell`, Hung 창 대상 시 UI 멈춤 `0ms` & 타 창 정상 배치 | 최대화 직후 DWM 실측이 지연되는 앱이 있으면 2차 보정 전 짧은 프레임 유예 추가; 특정 앱만 오차 시 수동 매트릭스 제약 기록 |
| **PoC-2** | **드래그 상태 머신·리사이즈·Esc·Aero Snap·오버레이·PowerToys:** (1) Aero Snap 복원 드래그, (2) 혼합 DPI 경계 드래그, (3) 4변 리사이즈, (4) Esc 취소, (5) 상단 에지 Aero Snap, (6) VS Code·Chrome 일반/탭 분리 드래그, (7) 사전 워밍 `AllowsTransparency` 표시 지연, (8) 실제 PowerToys `shiftDrag=false` 동작 확인 | 리사이즈/Esc 오스냅 `0건`, Aero Snap 복원/혼합 DPI 오탐 `0건`, 상단 에지 120ms 후 존 유지, 오버레이 `≤ 50ms` | VS Code/Chrome 탭 분리 이벤트 미발생 시 v1.0 문서에 미지원 명시 후 v1.1 이관; `AllowsTransparency` `> 50ms` 시 Win32 Layered Window 직접 렌더링으로 교체 |
| **PoC-3** | **양방향 ACL IPC & `TaskbarCreated`:** (1) 관리자 선행→일반 후행, (2) 일반 선행→관리자 후행, (3) UAC 취소 시 기존 앱 생존, (4) 관리자 실행 중 `explorer.exe` 재시작 트레이 복구 (각 5회) | 4개 시나리오 100% 통과, `UnauthorizedAccessException` `0건` | `MutexSecurity` 권한 부족 시 `Local\` 접근 규칙 조정 재검증; 미해결 시 관리자 수동 재시작을 v1.1로 연기 |

---

## 5. 자동화 테스트 (`tests/Keytile.Tests`, xUnit)

1. **`LayoutMathTests`:** 홀수 너비(`1366, 1920, 2560, 3440, 3840`) 13종 분수 0px 경계, `AwayFromZero` 통일(50% 프리셋 == 50% 커스텀 존), 인접 `Dip` 존 0px 경계(125%/150%) 및 **소형 모니터 `Dip` 클램핑**, 음수 좌표, 반개구간 `[L,R)×[T,B)`, `StrictlyContains` 공유 변 포함 경계식 + 부분 겹침 `Order` 우선순위, 최소/최대 크기 클램핑.
2. **`DragSnapStateMachineTests`:** `FakeClock` + `FakeDragProbe`로 (1) `VK_LBUTTON` 미눌림(`Alt+Space`) 즉시 무시, (2) `500ms` 지연 후 Aero Snap/최대화 1회 복원 → 정상 이동 유지, (3) 혼합 DPI 전환 틱 → 오탐 없음, (4) **`Top-Left` 모서리 포함 4변 연속 2틱 리사이즈 → 즉시 취소**, (5) `Esc` 키 및 `endRect == initialRect` → 무스냅, (6) `≤ 50ms` Shift 래치 확정 및 `> 50ms` 취소 검증.
3. **`WindowPlacementPlannerTests` & `PlacementDispatcherTests`:** `WS_EX_TOOLWINDOW` 유무별 `rcNormalPosition` 좌표 분기, DWM 실측/폴백, `> 1px` 사후 검증 1회 재시도, **`PlacementEpoch` 연속 단축키/새 드래그 시 이전 `+120ms` 검증 취소**, `_inFlightByHwnd` Hung 스레드 비누적 및 정상 창 비차단 검증.
4. **`HotkeyValidatorTests`:** `Win` 키, 단독 `Shift`/`Alt`+문자, `Ctrl` 단독+문자, 13종 예약 조합 차단 및 `F1~F12` 1+ 보조키 허용 검증.
5. **`ConfigServiceTests`:** 원자적 저장, `.bak.latest` + 10분/세션 장기 스냅샷 3세대 로테이션, 손상 격리 및 순차 복구 탐색, `ConfigValidator` 정규화, `HotkeyBinding` `virtualKey` 직렬화, `IConfigMigration`.
6. **`PowerToysDetectorTests`:** 미실행, `enabled.FancyZones=false`, `shiftDrag=true`, `shiftDrag=false`, 손상 JSON 폴백 검증.

---

## 6. 구현 마일스톤 (승인 후 진행)

1. **Step 1 — Phase 0 PoC (PoC-0 ~ PoC-3):** 솔루션 최소 하네스 구성 및 4대 PoC 실측 검증 → 결과 보고 후 Go/No-Go 확정.
2. **Step 2 — 순수 코어 & 단위 테스트:** `Models`, `LayoutMath`, `DragSnapStateMachine`, `WindowPlacementPlanner`, `HotkeyValidator`, `ConfigService`, `PowerToysDetector` + xUnit 100% 통과.
3. **Step 3 — Win32 시스템 서비스 계층:** `MonitorService`, `WindowFilterService`, `WindowManagerService`, `PlacementDispatcher`, `MessageWindow`, `HotkeyService`, `SingleInstanceService`, `StartupService`, `TrayIconService`.
4. **Step 4 — WPF 설정 UI (Windows 11 라이트, 지연 생성) & A안 지정 영역 설정:** 기본 분할 탭(확정 13종 기본값·10초 체험 배너·IME 녹화·기본값 복원/전체 비우기), 지정 영역 설정(상단 1줄 `지정 영역 설정 ?`+`+ 영역 추가`, 좌측 대형 미리보기+세부 설정, 우측 1열 드래그 순서 변경+`Delete` 삭제, 하단 `[복제] [삭제]`), 일반 설정(2개 카드), 좌하단 `일반/관리자 모드` 툴팁 + `스냅 기능` 토글, 트레이 팝업(`스냅 기능` 토글), 복구/PowerToys 다이얼로그.
5. **Step 5 — [v1.0 베타] `Shift + 드래그` & 사전 워밍 모니터별 오버레이 (`SnapOverlayManager`).**
6. **Step 6 — 빌드, 전체 단위 테스트, 수동 통합 매트릭스 및 메모리 실측 최종 검증.**
