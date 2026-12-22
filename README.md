# Keytile

**Windows 11용 경량 키보드 창 분할 & 지정 영역 스냅 매니저** (`v1.3.1`)

[![Latest Release](https://img.shields.io/github/v/release/korea-hkh/Keytile?label=%EC%B5%9C%EC%8B%A0%20%EB%A6%B4%EB%A6%AC%EC%8A%A4&color=0066CC)](https://github.com/korea-hkh/Keytile/releases/latest)
[![Download Installer](https://img.shields.io/badge/%EC%84%A4%EC%B9%98%20%ED%8C%8C%EC%9D%BC%20%EB%8B%A4%EC%9A%B4%EB%A1%9C%EB%93%9C-Keytile--Setup--v1.3.1--x64.exe-1B7F46)](https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-Setup-v1.3.1-x64.exe)
[![Download Portable](https://img.shields.io/badge/%ED%8F%AC%ED%84%B0%EB%B8%94%20ZIP%20%EB%8B%A4%EC%9A%B4%EB%A1%9C%EB%93%9C-win--x64-555555)](https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-v1.3.1-win-x64-self-contained.zip)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**단축키 한 번으로 1/2 · 1/3 · 2/3 · 4분할과 나만의 지정 영역에 창을 정확하게 배치**하고, **`Shift + 드래그` 스냅**으로 가로/세로 멀티 모니터별 레이아웃까지 자유롭게 전환할 수 있는 단일 목적 데스크톱 유틸리티입니다.

> **바로 다운로드 (Windows 11 x64 · .NET 런타임 포함):**
> - **[설치 파일 다운로드 (`Keytile-Setup-v1.3.1-x64.exe`, 권장)](https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-Setup-v1.3.1-x64.exe)**
> - **[포터블 ZIP 다운로드 (`Keytile-v1.3.1-win-x64-self-contained.zip`)](https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-v1.3.1-win-x64-self-contained.zip)**
> - **[최신 릴리스 페이지 전체 보기](https://github.com/korea-hkh/Keytile/releases/latest)** · **[SHA256SUMS.txt](https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/SHA256SUMS.txt)**

> **핵심 사양:** `.NET 10 (WPF + Win32 P/Invoke)` · 앱 본체 외부 런타임 NuGet 의존성 `0` · 트레이 유휴 메모리 `~27–31 MB` · 배치 응답 `5–8 ms` · 인접 경계 오차 `0 px` · xUnit 자동화 테스트 `114 / 114` 통과

---

## 주요 기능

### 1. 1:1 키보드 창 분할 & 유틸리티
- **기본 분할 프리셋 13종:** 1/2(좌·우·상·하), 1/3(좌·중앙·우), 2/3(좌·우), 쿼터뷰 4분할(좌상·우상·좌하·우하)을 정수 분수 연산과 창별 DWM 그림자 인셋 실측으로 **경계 틈 없이 (`0 px`)** 배치합니다.
- **유틸리티 & 멀티 모니터 5종:** 최대화/복원 토글, 화면 중앙 배치, 직전 크기 되돌리기(Undo), 이전/다음 모니터 이동(비율 유지 비례 변환).
- **동일 분할 반복 사이클:** 2.5초 안에 같은 방향 분할 단축키를 반복 입력하면 `1/2 → 1/3 → 2/3` 순으로 순환합니다.
- **복수 단축키 프로필:** 드롭다운에서 설정 프로필 전환·추가·**더블클릭 인라인 이름 변경**·삭제 가능.
- **충돌 없는 단축키 정책:** `Win` 키 및 OS 예약 조합 13종을 원천 차단하고, 일반 키는 보조키 2개 이상(`F1~F12`는 1개 이상)을 요구하며 한국어 IME 활성 상태에서도 정상 녹화됩니다.

### 2. 복수 레이아웃 세트, 편집 가능한 템플릿 & 3가지 지정 영역 편집
- **복수 레이아웃 세트:** 작업 상황(코딩, 문서, 울트라와이드, 세로 모니터 등)별로 지정 영역 묶음을 여러 개 만들고 **레이아웃 전환 단축키** 또는 트레이 팝업 메뉴로 즉시 전환할 수 있습니다. *(드롭다운 더블클릭으로 이름 변경)*
- **편집 가능한 기본 템플릿:** `직접 설정 · 기본 2분할 · 기본 3분할 · 기본 4분할`을 원클릭으로 채운 뒤, 잠금 없이 모든 영역의 크기·위치·이름·단축키를 자유롭게 수정할 수 있습니다.
- **3가지 편집 도구:**
  1. **화면 미리보기 편집:** 실제 모니터 종횡비가 유지되는 미리보기에서 영역 드래그 이동·8방향 크기 조절(조작 중 실제 화면에 **실시간 스포트라이트 컷아웃** 표시), 우측 목록 드래그 우선순위 변경·더블클릭 이름 편집·`Delete` 삭제.
  2. **전체화면 비주얼 에디터 (`화면에서 편집`):** 대상 모니터 전체 반투명 캔버스에서 빈 공간 드래그 생성·이동·8방향 리사이즈·자석 가이드.
  3. **열린 창 원클릭 캡처 (`창 캡처`):** 실행 중인 창의 현재 보이는 위치·크기를 그대로 지정 영역으로 저장.

### 3. `Shift + 드래그` 스냅 기능
- **모니터별 레이아웃 자동 전환:** 하단 `대상 모니터`에서 `모든 모니터 (기본)` 또는 개별 모니터(가로/세로) 전용 레이아웃을 지정하면, 창을 끌고 가는 모니터에 맞춰 스냅 오버레이가 실시간으로 전환됩니다. (`현재 선택 고정` 모드 전환 가능)
- **스냅 UX 옵션:** `Shift` 누르고 있기 / 한 번 눌러 켜기 토글, 빈 공간 드롭 시 가장 가까운 영역 자동 스냅, `Ctrl + 드래그` 인접 영역 병합 스냅.
- **안전한 드래그 판별:** 저수준 전역 키보드/마우스 훅 없이 `SetWinEventHook` + 드래그 중 폴링만 사용해 시스템 입력 지연이나 백신 오탐 위험을 줄였고, 리사이즈·`Esc` 취소·Aero Snap 복원·혼합 DPI 이동을 정확히 구분합니다.

### 4. 외부 앱 충돌 감지 & Windows 11 맞춤 편의성
- **`WinHotKey` 단축키 충돌 감지:** `%AppData%\WinHotKey\config.json` (및 MSIX 로밍 경로)을 읽기 전용으로 스캔해 실행 여부와 무관하게 중복 단축키의 정확한 항목명을 팝업·녹화 경고·상단 배너·툴팁으로 안내합니다.
- **PowerToys FancyZones 감지:** `shiftDrag` 설정 상태를 판별해 직접 충돌 시에만 경고 팝업을 띄웁니다.
- **테마 · 여백 · 제외 앱 · OSD · 백업 · 자동 업데이트:** Windows 11 시스템/라이트/다크 실시간 테마, 창 간격(`Gap`)·화면 여백(`Margin`) 슬라이더, 네이티브 앱 아이콘 + **한글 초성 검색**(예: `ㄱㅅㄱ`) 제외 앱 선택기, 클릭 투과 경량 OSD 토스트, JSON 설정 내보내기/가져오기 및 원자적 자동 백업, **GitHub Releases 기반 자동 업데이트 확인·SHA-256 무결성 검증·원클릭 설치/교체**.

---

## 기본 단축키 (기본 프로필: `설정 1`)

| 분류 | 동작 | 기본 단축키 |
| :--- | :--- | :--- |
| **1/2 분할** | 좌 · 우 · 상 · 하 절반 | `Alt + Shift + ← / → / ↑ / ↓` |
| **1/3 분할** | 좌 1/3 · 중앙 1/3 · 우 1/3 | `Ctrl + Alt + ← / ↓ / →` |
| **2/3 분할** | 좌 2/3 · 우 2/3 | `Ctrl + Alt + A / S` |
| **쿼터뷰 (4분할)** | 좌상 · 우상 · 좌하 · 우하 | `Ctrl + Alt + U / I / J / K` |
| **유틸리티 & 모니터 이동** | 최대화 토글 · 중앙 · Undo · 이전/다음 모니터 | 미지정 *(설정에서 자유 지정)* |

---

## 설치 및 실행

- **지원 환경:** Windows 11 x64 *(Windows 10 / ARM64는 미보증 Best-Effort)*
- **최신 릴리스 페이지:** [GitHub Releases (Latest)](https://github.com/korea-hkh/Keytile/releases/latest)
- **권장 설치 방식 — [Keytile-Setup-v1.3.1-x64.exe 다운로드](https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-Setup-v1.3.1-x64.exe):**
  - `.NET 10` 런타임이 포함된 **Self-Contained** 설치 파일로 별도 런타임 설치가 필요 없습니다.
  - 보호 경로(`C:\Program Files\Keytile`)에 설치되어 **관리자 권한 자동 시작(Task Scheduler)** 옵션을 안전하게 사용할 수 있으며, 설치 직후에는 일반 사용자 권한으로 실행됩니다.
  - 프로그램 제거 시 등록된 자동 시작 항목(`HKCU\Run` 및 작업 스케줄러)을 `--cleanup-all-startup`으로 자동 정리합니다.
- **포터블 방식 — [Keytile-v1.3.1-win-x64-self-contained.zip 다운로드](https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-v1.3.1-win-x64-self-contained.zip):**
  - 압축 해제 후 `Keytile.exe`를 바로 실행합니다. *(보안상 사용자 쓰기 가능 경로에서는 일반 모드 자동 시작만 허용됩니다.)*

---

## 빌드 · 테스트 · 패키징 (개발자용)

요구 사항: `.NET 10 SDK` (Windows x64), 인스톨러 빌드 시 `Inno Setup 6` (`ISCC.exe`)

```powershell
# 1. Release 빌드 및 단위 테스트 (114개)
dotnet build Keytile.sln -c Release
dotnet test Keytile.sln -c Release --no-build

# 2. 자체 포함(Self-Contained) 포터블 ZIP + Inno Setup 설치 파일 + SHA256SUMS.txt 생성 (publish\ 폴더 출력)
powershell -ExecutionPolicy Bypass -File .\scripts\publish-release.ps1 -SelfContained -Version 1.3.1

# 3. GitHub Releases 자동 배포 (태그 푸시 시 GitHub Actions가 테스트·패키징·업로드 자동 실행)
git tag v1.3.1
git push origin v1.3.1

# 4. 실측 PoC 검증 리포트 실행 (메모리·오버레이·DWM 배치 정밀도·단일 인스턴스 IPC)
Start-Process -FilePath .\publish\win-x64\Keytile.exe -ArgumentList @("--poc-verify", "$env:TEMP\keytile-poc.json") -Wait
Get-Content "$env:TEMP\keytile-poc.json"
```

---

## 설정 파일 및 CLI 옵션

- **설정 저장 경로:** `%AppData%\Keytile\config.json`
  - 원자적 임시 파일 교체 저장, 직전 백업(`config.bak.latest.json`), 3세대 장기 스냅샷(`config.snapshot.1~3.json`), 손상 시 원본 격리(`config.corrupted.<timestamp>.json`) 및 복구 다이얼로그 제공.
- **주요 CLI 인수:**
  - `--minimized` : 설정 창을 띄우지 않고 시스템 트레이로 바로 시작 (자동 시작 등록 시 사용)
  - `--show-settings` : 실행 즉시 설정 창 표시
  - `--poc-verify [outputPath]` : 내장 PoC(메모리·배치·IPC) 검증 JSON 출력 후 종료
  - `--cleanup-all-startup` : 등록된 일반/관리자 자동 시작 항목 일괄 제거 (언인스톨러 호출용)

---

## 프로젝트 구조 & 문서

```text
Keytile/
├── src/Keytile.App/          # WPF + Win32 앱 본체 (Models, Services, Native, Views, Controls, Themes)
├── tests/Keytile.Tests/      # xUnit 단위 테스트 스위트 (114개 테스트)
├── .github/workflows/release.yml # 태그 푸시 기반 GitHub Releases 자동 빌드·배포 워크플로
├── installer/Keytile.iss     # Inno Setup 6 Windows x64 설치 스크립트
├── scripts/publish-release.ps1 # 포터블 ZIP, 인스톨러, SHA256SUMS.txt 원클릭 패키징 스크립트
├── docs/ui-prototype.html    # v1.3 인터랙티브 UI 프로토타입
├── PRD.md                    # 제품 요구사항 정의서 (Rev 4.0)
├── TRD.md                    # 기술 요구사항 및 아키텍처 정의서 (Rev 4.0)
└── UI_SPEC.md                # UI 디자인·레이아웃 명세서 (Rev 2.0)
```

- [제품 요구사항 정의서 (PRD.md)](PRD.md)
- [기술 아키텍처 정의서 (TRD.md)](TRD.md)
- [UI 명세서 (UI_SPEC.md)](UI_SPEC.md)

---

## 라이선스

이 프로젝트는 [MIT License](LICENSE)를 따릅니다.
