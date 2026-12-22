# Keytile — 기술 요구사항 및 아키텍처 설계서 (TRD)

| 항목 | 내용 |
| :--- | :--- |
| **문서 개정** | Rev 4.0 (v1.3 현행 구현 기준 전면 현행화) |
| **최종 수정일** | 2026-12-22 |
| **현재 구현 버전** | **Keytile v1.3.1** (`schemaVersion: 3`) |
| **기준 문서** | [PRD.md](PRD.md) (Rev 4.0), [UI_SPEC.md](UI_SPEC.md) (Rev 2.0) |
| **지원 정책 (QA 범위)** | **Windows 11 x64** (현재 Microsoft 공식 지원 버전 — 기준 시점 25H2 이상에서 공식 QA 검증). 이전 Windows 11 빌드, Windows 10, ARM64는 Best-Effort(미보증). |
| **런타임 / 프레임워크** | .NET 10 (`net10.0-windows`, WPF, C# 13/14, `<Nullable>enable</Nullable>`, `<UseWindowsForms>false</UseWindowsForms>`) |
| **배포 모델** | 포터블 ZIP (**Framework-Dependent x64** 기본 / **Self-Contained x64** 선택) + **Inno Setup 6 x64 인스톨러** (`installer/Keytile.iss`, `scripts/publish-release.ps1`) |
| **외부 패키지 의존성** | 앱 본체 **없음** (순수 .NET 10 BCL + Win32 P/Invoke), 테스트 프로젝트만 `xUnit` |

---

## 1. 요구사항 추적성 (PRD Rev 4.0 → TRD Rev 4.0)

| PRD 항목 | 현행 구현 요약 | TRD 구현 모듈 |
| :--- | :--- | :--- |
| **FR-01** (13종 분할·5종 유틸·사이클·복수 프로필·IME·자체 분할) | `ShortcutProfile` 복수 프로필, 13종 분수 분할 + 5종 유틸(최대화·중앙·Undo·이전/다음 모니터), 2.5초 사이클, `Win` 금지·2+ 보조키·13종 OS 예약 차단, IME 안전 녹화, `MainWindow` 자체 배치 허용 | `HotkeyService`, `HotkeyValidator`, `HotkeyRecorderControl`, `WindowHistoryService`, `UtilityAndProfile` |
| **FR-02** (복수 레이아웃·편집 가능 템플릿·모니터별 설정·스포트라이트·B안·창 캡처) | `LayoutSet` 복수 관리, 편집 가능한 2/3/4분할 템플릿(`LayoutTemplates` + 선택적 `TemplateSplitPresetId`), 하단 `대상 모니터`(`모든 모니터 (기본)` + 개별 모니터 매핑), 미리보기 드래그/8핸들 + 실시간 스포트라이트, 전체화면 비주얼 에디터, DWM 열린 창 캡처 | `LayoutSet`, `LayoutMath`, `MainWindow`, `SnapOverlayManager`, `VisualZoneEditorWindow`, `WindowCaptureService` |
| **FR-03** (스냅 기능 & 스냅 UX 고도화) | 커서 모니터(`MonitorFromPoint`) 기준 `ResolveLayoutForMonitor` 동적 전환, `HoldShift`/`ToggleShiftTap`, `SnapToNearestZone`, `Shift+Ctrl` 인접 영역 병합, 고정 변 리사이즈 판별, Esc 취소, `≤ 50ms` 래치, `1×1` 사전 워밍 오버레이 | `DragSnapService`, `DragSnapStateMachine`, `SnapOverlayManager`, `SnapOverlayWindow` |
| **FR-04** (PowerToys & `WinHotKey` 충돌 감지) | PowerToys `shiftDrag` 구분 감지, **`WinHotKey` `config.json`(표준·MSIX) 읽기 전용 정밀 스캔**·경고 모달·실시간 녹화 경고·상단 배너·버튼 `⚠` 툴팁 | `PowerToysDetector`, `PowerToysWarningDialog`, `WinHotKeyConflictDetector`, `WinHotKeyWarningDialog` |
| **FR-05** (테마·Gap/여백·제외 앱·OSD·트레이·권한·자동 실행·인스톨러) | Windows 시스템/라이트/다크 실시간 테마, Gap/Margin 슬라이더, 비주얼 제외 앱 선택기(네이티브 아이콘·한글 초성 검색), OSD 토스트, 트레이 팝업(스냅/레이아웃/프로필 빠른 전환), User-SID ACL IPC, 보호 경로 Task COM API, `--cleanup-all-startup`, Inno Setup | `ThemeManager`, `InstalledAppSearchService`, `AppPickerDialog`, `OsdToastWindow`, `TrayIconService`, `TrayPopupWindow`, `SingleInstanceService`, `StartupService` |
| **NFR-01~03** (배치 정밀도·Hung 격리·무결성·마이그레이션) | `_inFlightByHwnd` 비누적 격리 + `PlacementEpoch` `+120ms` `> 1px` 재검증, `SetWindowPlacement`(`WS_EX_TOOLWINDOW` 분기)+`SetWindowPos`, 원자적 저장 + `.bak.latest` + 3세대 장기 스냅샷 + **`V1→V2→V3` 무손실 마이그레이션** | `PlacementDispatcher`, `WindowPlacementPlanner`, `WindowManagerService`, `ConfigService`, `ConfigMigrationV1ToV2`, `ConfigMigrationV2ToV3`, `ConfigValidator` |

---

## 2. 시스템 아키텍처 및 스레딩 모델

```mermaid
flowchart TD
    App["App Host (ShutdownMode=OnExplicitShutdown)"] --> CLI["CLI Router (--wait-pid, --apply/cleanup-startup-admin, --cleanup-all-startup, --poc-verify)"]
    App --> Ctrl["AppController (Central Orchestrator)"]

    Ctrl --> Single["SingleInstanceService (User-SID ACL Mutex + Event)"]
    Ctrl --> MsgWin["Hidden Top-Level MessageWindow (TaskbarCreated UIPI + WM_SETTINGCHANGE)"]
    Ctrl --> Config["ConfigService (Atomic + .bak.latest + 3-Gen Snapshots + V1→V2→V3 Migrations + Validator)"]
    Ctrl --> Startup["StartupService (HKCU Run / Protected-Path Task Scheduler COM API)"]
    Ctrl --> Theme["ThemeManager (System/Light/Dark ResourceDictionary Swap)"]
    Ctrl --> PT["PowerToysDetector (Startup & Toggle Check)"]
    Ctrl --> WHK["WinHotKeyConflictDetector (Read-Only config.json + MSIX Scan)"]

    MsgWin -->|"WM_HOTKEY (Foreground HWND)"| Hotkey["HotkeyService (Splits + Utilities + LayoutSwitch + Active Zones)"]
    MsgWin -->|"WM_TRAY / TaskbarCreated"| Tray["TrayIconService (Shell_NotifyIconW + TrayPopupWindow)"]
    MsgWin -->|"ImmersiveColorSet"| Theme

    Hotkey --> Dispatch["PlacementDispatcher (In-Flight HWND Guard + PlacementEpoch + Hung Isolation)"]
    Drag["DragSnapService (SetWinEventHook + 16ms Poll)"] --> SM["DragSnapStateMachine (Per-Monitor Layout + Toggle/Nearest/Merge)"]
    SM --> OverlayMgr["SnapOverlayManager (1x1 Pre-Warmed Zones + SpotlightCutout)"]
    SM --> Dispatch

    Dispatch --> Planner["WindowPlacementPlanner (Pure Logic)"]
    Dispatch --> WinMgr["WindowManagerService (DWM + Placement + >1px Verify)"]
    Dispatch --> Hist["WindowHistoryService (Undo Stack + 2.5s Split Cycle)"]
    WinMgr --> Filter["WindowFilterService (Excluded Apps + Own MainWindow + Scoped Fullscreen)"]
    WinMgr --> Mon["MonitorService (Live Query, Zero Stale Cache)"]
    Planner --> Math["LayoutMath (AwayFromZero Edges + Gap/Margin + Templates + Nested/Order HitTest)"]

    Ctrl --> OSD["OsdToastWindow (Click-Through Toast)"]
    Tray -->|"Lazy Create / Close-to-Trim"| MainWin["MainWindow (WPF Fluent Light/Dark UI)"]
    MainWin --> VisualEd["VisualZoneEditorWindow (B-Plan Full-Screen Editor)"]
    MainWin --> Capture["WindowCaptureService (DWM Open Window Capture)"]
    MainWin --> AppPick["AppPickerDialog + InstalledAppSearchService (Icons + Choseong Search)"]
    Ctrl --> Dialogs["WinHotKeyWarningDialog / PowerToysWarningDialog / ConfigRecoveryDialog / ConfirmDialog"]
```

### 스레딩 및 비차단 규칙
- **UI 스레드 (STA):** `MessageWindow`, `RegisterHotKey`, `SetWinEventHook(WINEVENT_OUTOFCONTEXT)`, 드래그 전용 `DispatcherTimer(16ms)`, WPF UI(`MainWindow`, `TrayPopupWindow`, `SnapOverlayWindow`, `OsdToastWindow`, `VisualZoneEditorWindow`).
  - 타 프로세스 창 대상 동기 `SetWindowPos` / `SetWindowPlacement` 호출 금지.
  - 런타임 동기 파일 I/O 금지 *(예외: 콜드 스타트 시 `ConfigService.Load()`, 앱 종료/`WM_ENDSESSION` 시 `FlushSync()`, 사용자 명시적 내보내기/가져오기 및 경량 `WinHotKey` 설정 즉시 확인)*.
- **배치 격리 디스패처 (`PlacementDispatcher` — ThreadPool 격리 + 스레드 누적 차단):**
  - `_inFlightByHwnd` 딕셔너리로 각 `hwnd`의 실행 중 상태를 추적해, 이전 배치 호출이 실제 종료되기 전에는 동일 `hwnd`에 대해 새 스레드를 생성하지 않고 즉시 `TargetHung`을 반환.
  - 정상 창 배치와 타임아웃(`500ms`)된 Hung 스레드 슬롯을 분리해 Hung 창 발생 시에도 타 정상 창의 단축키 슬롯이 고갈되지 않도록 보장.
  - 각 `hwnd`마다 단조 증가 `PlacementEpoch` (`CancellationTokenSource`)로 동일 `hwnd`에 새 배치나 `MOVESIZESTART` 진입 시 진행 대기 중인 이전 `+120ms` 사후 검증을 즉시 취소.
- **IPC 대기 스레드 (MTA, Background):** `SingleInstanceService`의 `WaitHandle.WaitAny([showEvent, shutdownEvent])`.
- **백그라운드 I/O (`Task.Run`):** `ConfigService` 디바운스 저장(`SemaphoreSlim(1,1)`), `PowerToysDetector`, `WinHotKeyConflictDetector` 비동기 시작 검사, `InstalledAppSearchService.WarmUpAsync()`, `StartupService` Task Scheduler COM 호출.

---

## 3. 핵심 컴포넌트 상세 기술 명세

### 3.1 메시지 창, 트레이 아이콘, 테마 & 메모리 관리 (`MessageWindow`, `TrayIconService`, `ThemeManager`)
1. **Top-Level Hidden Window + `TaskbarCreated` UIPI 허용:**
   - `HwndSource`(`WS_POPUP`, `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`) 생성 직후 `ChangeWindowMessageFilterEx(msgHwnd, wmTaskbarCreated, MSGFLT_ALLOW, 0)` 호출로 관리자 실행 시에도 `explorer.exe` 재시작 트레이 복구 보장.
   - `WM_SETTINGCHANGE`에서 `SPI_SETWORKAREA` 변경과 `ImmersiveColorSet`(Windows 테마 변경)을 구분해 각각 `DisplayOrWorkAreaChanged`와 `SystemThemeChanged` 이벤트 발행.
2. **트레이 팝업 (`TrayPopupWindow`) & 유휴 메모리 회수:**
   - `Shell_NotifyIconW` + 경량 WPF 팝업 `Window`(`264 DIP`, `Deactivated` 시 즉시 `Close()`).
   - 구성: `설정 열기`, `스냅 기능` 토글, **`레이아웃 세트` 빠른 순환 전환**(2개 이상 시 표시), **`단축키 프로필` 빠른 순환 전환**(2개 이상 시 표시), `Keytile 종료`.
   - `MainWindow.Closed` 시 참조 해제 후 `ApplicationIdle`에서 `AppController.TrimIdleMemory()`(GC + `EmptyWorkingSet`) 호출로 트레이 유휴 메모리를 `~31MB` 수준으로 유지.
3. **실시간 테마 엔진 & UI 시각 밀도 최소화 (`ThemeManager`, `KeytileTheme.xaml`, `MainWindow`):**
   - `Themes/LightColors.xaml` · `Themes/DarkColors.xaml`의 색상 브러시 리소스를 런타임에 교체(`DynamicResource` 기반), `KeytileTheme.xaml`의 컨트롤 스타일(Fluent 둥근 `CheckBox`, 슬림 필 `ScrollBar`, `Slider`, `?` 툴팁 배지)이 즉시 전환됨.
   - `레이아웃 · 지정 영역` 탭 전체(헤더·템플릿·화면 미리보기·단위·스냅 기능·우선 영역 순서·대상 모니터)와 `일반 설정`의 `스냅 기능`(`베타` 배지 제거 포함)·`앱 테마`·`제외 앱 목록`에서 시각적 `?` 배지를 제거하고, `SnapUxOptionsPanel` 보조 옵션을 2열 한 줄(`UniformGrid Columns="2"`)로 정리. 상세 설명은 본 PRD/TRD 문서와 컨트롤 기본 `ToolTip`에 유지.
   - `LayoutDropdownItem` / `TemplateDropdownItem` / `MonitorDropdownItem` 레코드에 `ToString() => DisplayText`를 오버라이드하고 `KeytileTheme.xaml` `ComboBox` `ContentSite`에 `ContentTemplateSelector`/`ContentStringFormat`을 바인딩해 닫힌 선택창과 드롭다운 목록의 텍스트 일치를 보장.

---

### 3.2 모니터 조회 (`MonitorService`) — 무캐시 실시간 조회
- 배치·스냅 시 `MonitorFromWindow` / `MonitorFromPoint` + `GetMonitorInfoW` + `GetDpiForMonitor`를 실시간 호출(`< 0.1ms`)해 작업 표시줄 이동(`SPI_SETWORKAREA`)·DPI 변경 시 낡은 `WorkArea` 캐시 버그를 원천 제거.
- `MonitorSnapshot`은 `DeviceName`(`\\.\DISPLAY1` 등, 모니터별 레이아웃 매핑 키), `IsPortrait`, `OrientationLabel`(`가로`/`세로`), `DisplayLabelWithOrientation` 제공.

---

### 3.3 좌표 수학, 템플릿 정밀도 & 히트테스트 (`LayoutMath` — 순수 함수)
1. **전 수식 `MidpointRounding.AwayFromZero` + 양 끝 경계 환산 + `Gap`/`Margin` 통일:**
   - `ApplyScreenMargin(workArea, scaleX, scaleY, screenMarginDip)`: 화면 외곽 여백 적용(소형 모니터 최소 `200px` 보호).
   - **분할 프리셋 (`ComputeSplitRect`):** `left = padded.Left + RoundAway(padded.Width * (double)colStart / colCount)`, `right = padded.Left + RoundAway(padded.Width * (double)colEnd / colCount)`. 인접 내부 경계에만 `windowGapDip`의 절반씩(`leftHalfX`/`rightHalfX`) 인셋 적용해 인접 창 간격 정확 일치.
   - **지정 영역 & 편집 가능한 템플릿 (`ComputeCustomZoneRect`):**
     - `zone.TemplateSplitPresetId.HasValue`일 때 `ComputeSplitRect`로 직접 위임해 **2/3/4분할 템플릿의 홀수 해상도 0px 경계와 `WindowGapPx`를 완벽히 유지**. 사용자가 드래그·수치·단위·비주얼 에디터로 크기를 직접 수정하는 순간 `TemplateSplitPresetId = null`로 해제되어 일반 `%`/`Dip` 좌표 계산으로 전환.
     - `Percentage`: 양 끝 경계 반올림 + 작업 영역 클램핑.
     - `Dip`: 96 DPI 논리 픽셀 양 끝 경계 환산 + 소형 모니터 `rcWork` 클램핑.
2. **반개구간 히트테스트 & 스냅 보조 (`ResolveHitZone`, `ResolveNearestZone`):**
   - `PixelRect.Contains(x, y)` = `[Left, Right) × [Top, Bottom)`.
   - 겹침 우선순위: `StrictlyContains` 내부 영역 보호 → `Order` 오름차순 → 중심점 거리 제곱 → `Id` Ordinal.
   - `ResolveNearestZone`: 빈 공간 드롭 시 사각형 외곽 최단 거리 제곱 기준 가장 가까운 활성 영역 선택.
3. **유틸·비주얼 편집 순수 함수:**
   - `ComputeCenteredRect`, `ComputeCrossMonitorTransferRect` (모니터 간 비율 비례 이동 + 소형 모니터 클램핑).
   - `ApplyInteractiveDrag` (8방향 리사이즈·이동 + 최소 크기/경계 클램핑), `PixelRectToZoneCoordinates`, `SnapToMagneticGuides` (1/4·1/3·1/2·2/3·3/4 및 형제 영역 경계 자석 스냅), `PlanPostClamp`.

---

### 3.4 창 필터링 & 모니터 범위 한정 전체화면 (`WindowFilterService`)
- `IsManageableWindow(hwnd)`: `IsWindow`, `IsWindowVisible`, `GA_ROOT`, 셸 클래스 제외, `DWMWA_CLOAKED == 0`, `WS_CHILD` 제외, `ExcludedProcessNames` 블랙리스트 프로세스 제외.
- **자사 `MainWindow` 자체 배치 지원:** `allowedOwnWindowProvider`로 `MainWindow` HWND는 허용(단, `IsRecordingHotkey == true` 중에는 `AppController`에서 차단), 그 외 자사 보조 창(오버레이·트레이 팝업·OSD)은 제외.
- `IsManageableWindowIgnoringExclusions`: 열린 창 캡처 및 제외 앱 선택기에서 제외 목록 등록 앱도 탐색 가능하도록 분리.
- `IsWindowFullscreen(hwnd, monitor)`: 대상 창 자체의 보더리스 전체화면 또는 포그라운드 `QUNS_RUNNING_D3D_FULL_SCREEN`일 때만 해당 모니터에 한정해 무시.

---

### 3.5 정밀 창 배치, Undo & 분할 사이클 (`PlacementDispatcher`, `WindowManagerService`, `WindowHistoryService`)
- **배치 파이프라인:** Epoch 갱신 + `_inFlightByHwnd`/`IsHungAppWindow` 가드 → 필터/전체화면 확인 → `WindowHistoryService`에 배치 전 직전 사각형 기록(Undo용) → 최대화/최소화 `SetWindowPlacement`(`WS_EX_TOOLWINDOW` 분기) → 창별 DWM 인셋 실측 + 1차 `SetWindowPos` → 혼합 DPI/최대화 직후 2차 보정(`≤ 100ms` SLA) → `PlanPostClamp` 최소 크기 클램핑 → `+120ms` `PlacementEpoch` 비동기 사후 검증(`> 1px` 시 1회 재보정).
- **분할 사이클 (`WindowHistoryService.ResolveCyclePreset`):** 동일 `hwnd`에 `2.5초` 이내 동일 계열 분할 키 반복 시 `HalfLeft → ThirdLeft → TwoThirdsLeft → HalfLeft` 등 순환.
- **유틸리티 배치:** `MaximizeToggle`, `CenterWindow`, `UndoPlacement`(직전 복원), `MoveToPreviousMonitor` / `MoveToNextMonitor`(순환 모니터 목록 기준 비례 이동).

---

### 3.6 전역 단축키, 레이아웃 전환 & 안전 검증 (`HotkeyService`, `HotkeyValidator`, `HotkeyRecorderControl`)
- **등록 대상 (`HotkeyActionTarget`):**
  1. 활성 `ShortcutProfile`의 13종 `SplitPresetId`
  2. 활성 `ShortcutProfile`의 5종 `UtilityActionId`
  3. 모든 `LayoutSet`의 `SwitchHotkey` (`LayoutSwitchId`)
  4. 활성 `LayoutSet`의 지정 영역 `CustomZone.Hotkey` (`CustomZoneId`) — *레이아웃 전환 시 활성 레이아웃의 영역 단축키만 교체 등록되므로 서로 다른 레이아웃의 영역 간 단축키 재사용이 가능*
- **조합 안전 검증 (`HotkeyValidator`):** `Win` 키 금지, 13종 OS 예약 조합 차단, 일반 키 보조키 2개 이상(`F1~F12` 1개 이상), 내부 중복 검증.
- **녹화 컨트롤 (`HotkeyRecorderControl`):** IME 비활성화 + `ImeProcessedKey`/`SystemKey` 추출, `IsExternalConflict` 및 `ConflictDetailTooltip` 의존성 속성으로 OS 선점 또는 `WinHotKey` 충돌 시 주황 `⚠` 배지와 정확한 충돌 대상 툴팁 표시.

---

### 3.7 `Shift + 드래그` 상태 머신, 오버레이 & 비주얼 에디터 (`DragSnapService`, `DragSnapStateMachine`, `SnapOverlayManager`, `VisualZoneEditorWindow`, `WindowCaptureService`)
1. **모니터별 동적 레이아웃 스냅 (`IDragEnvironmentProbe.GetActiveSnapZones(MonitorSnapshot?)`):**
   - 드래그 폴링(`16ms`)마다 커서 모니터(`MonitorFromPoint`)를 조회하고 `AppConfig.ResolveLayoutForMonitor(cursorMonitor)`로 해당 모니터 전용 레이아웃(또는 `ActiveLayoutFixed` 시 활성 레이아웃)의 존 세트를 즉시 투영.
   - `WindowGapPx`와 `ScreenMarginPx`가 스냅 오버레이와 실제 배치 좌표 모두에 일관 적용.
2. **스냅 UX & 안정성:**
   - `HoldShift` / `ToggleShiftTap` 모드, `SnapToNearestZone` 빈 공간 폴백, `Shift+Ctrl` 인접 영역 합집합 병합(`PixelRect.Union`).
   - `VK_LBUTTON` + `WM_NCHITTEST` + 시간 제한 없는 Anchoring-Edge 연속 리사이즈 감지(`_anchoredResizeTicks >= 2`, DPI 전환 면제), `Esc` 취소, `≤ 50ms` 래치.
3. **`1×1` 사전 워밍 오버레이 (`SnapOverlayManager` / `SnapOverlayWindow`):**
   - `ZonesOverlay` 모드(스냅용)와 `SpotlightCutout` 모드(미리보기 드래그 시 `CombinedGeometry.Exclude` 컷아웃 + `HWND_NOTOPMOST` + `SetWindowPos(overlayHwnd, mainWindowHwnd, ...)`로 `MainWindow` 바로 아래 Z-order 유지) 겸용.
   - 숨김 시 즉시 `1×1` 축소로 유휴 백버퍼 메모리 회수.
4. **B안 비주얼 에디터 & 열린 창 캡처:**
   - `VisualZoneEditorWindow`: 대상 모니터 작업 영역 전체화면 반투명 캔버스, 빈 공간 드래그 생성·이동·8방향 리사이즈·자석 가이드(드래그 시 `TemplateSplitPresetId` 자동 해제), DeepClone 기반 `Esc` 무손실 취소.
   - `WindowCaptureService`: `DWMWA_EXTENDED_FRAME_BOUNDS` 기반으로 외부 창의 보이는 위치·크기를 `%` 또는 `Dip` 지정 영역으로 원클릭 변환.

---

### 3.8 외부 앱 충돌 감지기 (`PowerToysDetector`, `WinHotKeyConflictDetector`)
1. **PowerToys FancyZones (`PowerToysDetector`):**
   - 프로세스(`PowerToys`, `PowerToys.FancyZones`) + `%LocalAppData%\Microsoft\PowerToys\settings.json` (`enabled.FancyZones`) + `FancyZones\settings.json` (`properties.fancyzones_shiftDrag.value`) 분석 → `NoConflict` / `DirectShiftDragConflict` / `VisualInterferenceOnly` / `PotentialConflictFallback`.
2. **`WinHotKey` 단축키 충돌 감지기 (`WinHotKeyConflictDetector`):**
   - 후보 경로 탐색(`IWinHotKeyEnvironment` 추상화): `%AppData%\WinHotKey\config.json` 및 `%LocalAppData%\Packages\*WinHotKey*\LocalCache\Roaming\WinHotKey\config.json` 중 가장 최근 수정 파일 선택.
   - `FileShare.ReadWrite | FileShare.Delete`로 읽기 전용 로드(WinHotKey 저장과 충돌 없음, 파일 부재/손상 시 무음 안전 폴백).
   - `items[]` 중 `enabled != false`이고 `Win` 보조키를 쓰지 않는 항목의 `{ modifiers, virtualKey }`를 정규화 서명(`{modMask}:{vk}`)으로 인덱싱해 Keytile의 기본 분할·유틸·활성 레이아웃 영역·레이아웃 전환 단축키 전체와 O(1) 교차 검증.
   - 결정론적 `ConflictFingerprint`로 세션 내 동일 충돌 팝업 중복 표시를 억제하며, `WinHotKeyWarningDialog`는 항목별 충돌 상세·`다시 표시하지 않음`·`단축키 변경하러 가기`(충돌 탭 자동 이동) 제공.

---

### 3.9 설치 앱 검색 & OSD (`InstalledAppSearchService`, `AppPickerDialog`, `OsdToastWindow`)
- `InstalledAppSearchService`: Registry(`App Paths`, `Uninstall` HKLM/HKCU/WOW6432Node), 시작 메뉴 `.lnk`(WScript.Shell COM 대상 해석), 주요 내장 앱, 현재 실행 중 창 프로세스를 비동기 병합 수집하고, `SHGetFileInfoW`로 네이티브 Windows 아이콘 추출 + 한글 초성 분해(`ㄱ~ㅎ`) 검색 지원.
- `OsdToastWindow`: `WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` 클릭 투과 경량 토스트(배치/스냅/프로필·레이아웃 전환 알림).

---

### 3.10 단일 인스턴스, 권한 보안 경계, 자동 실행 및 인스톨러 (`SingleInstanceService`, `StartupService`, `installer/Keytile.iss`)
- **CLI 유지보수 라우터 (`Program.Main` 최상단):** `--apply-startup-admin`, `--cleanup-startup-admin`, `--cleanup-all-startup`, `--poc-verify [outPath]`, `--wait-pid <pid>`, `--minimized`, `--show-settings`.
- **양방향 User-SID ACL IPC:** `Local\Keytile_SingleInstance_Mutex_v1` 및 `Local\Keytile_ShowSettings_Event_v1` 모두에 현재 사용자 SID 권한 부여.
- **안전한 UAC 승격 재시작:** `Process.Start(runas, "--wait-pid <pid> --show-settings")` 성공 확인 후에만 기존 프로세스 `FlushSync()` 및 종료.
- **보호 경로 검증 + Task Scheduler 2.0 COM API:** `Program Files` 하위 비쓰기 ACL 경로에서만 `AdminTaskScheduler`(`RunLevel = HighestAvailable`) 허용, 메모리 XML 문자열로 직접 등록·삭제.
- **전용 인스톨러 (`installer/Keytile.iss` & `scripts/publish-release.ps1` & `.github/workflows/release.yml`):** `Program Files\Keytile` 설치, `AppMutex` 검사, `[Run]`에 `runasoriginaluser` 적용(일반 설치 완료 및 `/KEYTILE_RELAUNCH` 사일런트 자동 업데이트 후 일반 사용자 권한으로 재실행), `[UninstallRun]`에서 `Keytile.exe --cleanup-all-startup` 자동 실행. `publish-release.ps1`은 `ISCC.exe` 자동 탐지 및 `SHA256SUMS.txt` 생성을 포함하며, `.github/workflows/release.yml`이 `v*.*.*` 태그 푸시 시 테스트·패키징·GitHub Releases 업로드를 자동화.
- **GitHub Releases 자동 업데이터 (`UpdateService`, `UpdateAvailableDialog`):** 외부 NuGet 없이 `HttpClient` + `System.Text.Json` + `SHA256`으로 구현. 수동 리다이렉트 추적(최대 5홉)으로 모든 URL/리다이렉트를 공식 GitHub HTTPS 호스트로 제한하고, `SHA256SUMS.txt` 상수 시간 해시 검증 실패 시 즉시 중단(Fail-Closed). 설치판은 `SingleInstance.ReleaseMutexForHandoff()` 후 `/SILENT /CLOSEAPPLICATIONS /NORESTART /KEYTILE_RELAUNCH`로 인스톨러를 실행(UAC 취소 시 뮤텍스 복구), 포터블판은 Zip-Slip 검증 압축 해제 후 분리된 PowerShell 교체 스크립트로 PID 종료 대기·파일 교체·재실행 수행.

---

### 3.11 설정 저장, 무손실 마이그레이션 & 의미 검증 (`ConfigService`, `ConfigMigrationV1ToV2`, `ConfigMigrationV2ToV3`, `ConfigValidator`)
- **파일 구성 (`%AppData%\Keytile\`):** `config.json`, `config.json.tmp`, `config.bak.latest.json`, `config.snapshot.1~3.json`(세션 1회 또는 10분+해시 변경 시 로테이션), `config.corrupted.<ts>.json`.
- **무손실 마이그레이션 파이프라인 (`schemaVersion: 1 → 2 → 3`):**
  - `ConfigMigrationV1ToV2`: 단일 `splitHotkeys` → `shortcutProfiles[0]` (`설정 1`), v1.2 `general` 기본값 주입.
  - `ConfigMigrationV2ToV3`: 단일 `customZones` → `layoutSets[0]` (`내 지정 영역`), `monitorLayoutBindings`, `builtInTemplateHotkeys`, v1.3 `general` 기본값(`snapTarget: PerMonitorLayout`, `enableWinHotKeyConflictCheck: true`) 주입.
- **의미 검증 (`ConfigValidator`):** 좌표/크기 클램핑, 중복 ID 치환, 위반/중복 단축키 정리, 삭제된 레이아웃을 가리키는 `monitorLayoutBindings` 정리, 레거시 읽기 전용 `template-*` ID가 남아 있는 경우 편집 가능한 `LayoutSet`으로 자동 구체화.
- **내보내기/가져오기:** `ExportToFile` / `TryImportFromFile` (가져오기 시 대상 PC의 `StartupMode` 보존).

---

## 4. PoC 검증 기준 및 실측 결과 (`--poc-verify`)

| PoC ID | 검증 대상 및 시나리오 | 통과 기준 (Go) | v1.3 실측 결과 | 판정 |
| :--- | :--- | :--- | :--- | :---: |
| **PoC-0** | 설정 창 3회 열기/닫기 후 트레이 유휴 메모리 + `1×1` 사전 워밍 오버레이/스포트라이트 확장 지연 | WS `≤ 80MB`, Private WS `≤ 55MB`, 오버레이 `≤ 50ms` | **WS `27.29~31.11 MB`**, **Private WS `27.64~31.41 MB`**, 오버레이 **`10~17 ms`**, 스포트라이트 **`14~15 ms`** *(배포본 Self-Contained 기준 WS `27.29 MB`)* | **PASS** |
| **PoC-1** | 일반/최대화 창 1/3 분할 배치 정밀도, 창별 DWM 인셋 실측, 배치 응답 속도 | 경계 오차 `≤ 1px`, 초기 배치 `≤ 100ms` | 일반 **`5 ms`**, 최대화 복원 **`8 ms`**, DWM `7,0,7,7`, 경계 오차 **`0 px`** | **PASS** |
| **PoC-2** | 리사이즈 vs 이동(Aero Snap 복원·혼합 DPI·4변 리사이즈·Esc 취소·Toggle/Nearest/Merge) 상태 머신 및 PowerToys 판정 | 오스냅·오탐 `0건`, PowerToys 모드별 분기 정확 | `DragSnapStateMachineTests` + `V12/V13FeaturesTests` + `PowerToysDetectorTests` 전 항목 통과 | **PASS** |
| **PoC-3** | User-SID ACL Mutex/Event 단일 인스턴스 신호, `TaskbarCreated` UIPI 허용, 포터블 경로 관리자 자동 실행 차단 | 전 항목 100% 통과, 예외 `0건` | 7/7 검사 항목 전부 `true` | **PASS** |

---

## 5. 자동화 테스트 스위트 (`tests/Keytile.Tests`, xUnit — 총 114개 통과)

1. **`LayoutMathTests`:** 홀수 너비 13종 분수 0px 경계, `AwayFromZero` 통일, `Dip` 0px 경계 및 소형 모니터 클램핑, 반개구간, `StrictlyContains` + `Order` 우선순위, 최소/최대 크기 사후 클램핑.
2. **`VisualEditorMathTests`:** 8방향 인터랙티브 드래그/리사이즈, 최소 크기·경계 클램핑, 픽셀↔`%`/`Dip` 왕복 변환, 자석 가이드 스냅.
3. **`DragSnapStateMachineTests`:** `VK_LBUTTON` 미눌림 무시, 지연된 Aero Snap/최대화 복원 유지, 혼합 DPI 전환 면제, `Top-Left` 포함 4변 연속 2틱 리사이즈 차단, `Esc`·원위치 복귀 취소, `≤ 50ms` 래치 검증.
4. **`WindowPlacementPlannerTests` & `PlacementDispatcherTests`:** `WS_EX_TOOLWINDOW` 분기, DWM 실측/폴백, `> 1px` 사후 재시도, `PlacementEpoch` 취소, `_inFlightByHwnd` Hung 격리 및 정상 창 비차단.
5. **`HotkeyValidatorTests`:** `Win` 키, 1개 보조키 일반 키, 13종 예약 조합 차단 및 `F1~F12` 허용 검증.
6. **`ConfigServiceTests`:** 원자적 저장, `.bak.latest` + 10분/세션 3세대 장기 스냅샷 로테이션, 손상 격리·복구 탐색, `ConfigValidator` 정규화, `FlushSync`, `IConfigMigration`.
7. **`PowerToysDetectorTests`:** 미실행, `FancyZones=false`, `shiftDrag=true`, `shiftDrag=false`, 손상 JSON 폴백.
8. **`V12FeaturesTests`:** Gap/Margin 분수 계산, 분할 사이클, 중앙/최대화/Undo/모니터 이동, `ToggleShiftTap`/`SnapToNearest`/`Shift+Ctrl` 병합, `V1→V2` 마이그레이션 + 내보내기/가져오기, 실행 파일명 파싱 및 한글 초성 검색.
9. **`V13FeaturesTests`:** `V2→V3` 마이그레이션 및 복수 레이아웃 왕복 저장, 편집 가능한 2/3/4분할 템플릿 0px 분수·Gap 반영 및 수동 편집 시 `TemplateSplitPresetId` 해제, 레거시 읽기 전용 템플릿 ID 자동 구체화, 가로/세로 멀티 모니터 동적 스냅 전환 및 고정 모드, 레이아웃 전환 단축키 유일성·교차 레이아웃 영역 단축키 재사용, `WinHotKeyConflictDetector` 항목별 정밀 충돌 탐지 및 파일 부재/손상 안전 폴백.
10. **`UpdateServiceTests`:** SemVer 태그 파싱·비교, HTTPS GitHub 도메인 화이트리스트, `SHA256SUMS.txt` 파싱, GitHub API 응답(200/404/403/최신) 분기, 안전 리다이렉트+SHA-256 검증 성공, 위변조 해시·비인가 리다이렉트 차단, Zip-Slip 경로 이탈 차단, `AppConfig` 업데이트 설정 복제 보존.
