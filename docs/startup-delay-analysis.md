# Windows 부팅 직후 첫 실행 지연 원인 분석

- **대상 버전**: FileStar `v1.1.3` (`.NET 8`, WPF, `net8.0-windows`)
- **작성일**: 2026-12-08
- **배경**: 커밋 `#137`(`b802420`)에서 시작 시 폴더 트리 루트(드라이브·즐겨찾기) 프로빙을 백그라운드로 분리했으나, Windows 부팅 직후 FileStar를 처음 실행할 때 여전히 창 표시가 늦어지는 현상의 원인을 코드·환경 양면으로 분석한 문서입니다.

---

## 1. 코드 내부의 동기 블로킹 원인 (`window.Show()` 전/직후)

`FileStar/App.xaml.cs`에서 `new MainWindow(new MainViewModel(...))` 생성자가 `vm.Start()`를 동기 실행한 뒤에야 `window.Show()`가 호출됩니다. 따라서 `vm.Start()`와 초기 바인딩 단계에 남아 있는 동기 디스크·드라이브·셸 호출은 **첫 창이 화면에 뜨는 시점을 직접 지연**시킵니다.

### 1-1. 저장된 모든 탭 및 두 창 보기 경로의 동기 `Directory.Exists()` 검사

- **위치**:
  - `FileStar/ViewModels/MainViewModel.cs` (`Start()`, 162–179행)
  - `FileStar/Services/Locations.cs` (`IsFolder()`, 83행)
  - `FileStar/ViewModels/MainViewModel.Dual.cs` (`SetDualPane()`, 52행)
- **내용**:
  - 이전 세션에 열려 있던 모든 탭(`Settings.Tabs`)과 두 창 보기 경로(`Settings.DualPanePath`)에 대해 `Locations.IsFolder(path)`(`Directory.Exists(path)`)를 UI 스레드에서 동기 실행합니다.
- **영향**:
  - 탭 중 하나라도 **네트워크 드라이브(`Z:\`), UNC 공유 폴더(`\\server\share`), 부팅 직후 초기화 중인 클라우드 드라이브(OneDrive/Google Drive/RaiDrive), 절전 상태 외장 HDD, WSL 경로(`\\wsl.localhost\...`)**이면 응답 대기 또는 타임아웃 동안 창 자체가 표시되지 않습니다.

### 1-2. 현재 폴더까지 폴더 트리를 동기 확장 (`Tree.Sync` → `LoadChildren`)

- **위치**:
  - `FileStar/ViewModels/MainViewModel.cs` (`ShowCurrent()`, 421행)
  - `FileStar/ViewModels/FolderTreeViewModel.cs` (`Sync()` / `Descend()`, 152–247행)
  - `FileStar/ViewModels/FolderNode.cs` (`LoadChildren()` / `Folder()` / `MayHaveSubfolders()`, 211–225행, 457–470행)
- **내용**:
  - 커밋 `#137`에서 트리 루트 프로빙은 비동기화되었지만, 활성 탭 경로를 따라 트리를 펼치는 `Tree.Sync(path)`는 로컬·매핑 드라이브에 대해 여전히 UI 스레드에서 동기 실행됩니다.
  - 경로의 각 상위 단계마다 `GetSubfolders(FullPath)`를 동기 호출하고, 그 안의 **모든 형제 폴더 각각**에 대해 `MayHaveSubfolders()`(`Directory.EnumerateDirectories(path, "*", Options).Any()`)를 동기 호출합니다.
- **영향**:
  - 부팅 직후 OS의 NTFS 파일/디렉터리 캐시가 비어 있는 상태(Cold Cache)에서 깊은 경로와 다수의 형제 폴더를 동기 열거하면 디스크 I/O가 누적되어 지연됩니다.

### 1-3. 창 표시 전 드라이브 상태·볼륨명·여유 공간 동기 조회

- **위치**:
  - `FileStar/ViewModels/MainViewModel.cs` (`ShowCurrent()`, 408·423행)
  - `FileStar/Services/Locations.cs` (`RootLabel()` / `DriveState()`, 132–157행; `DriveSpaceText()`, 195–208행)
  - `FileStar/ViewModels/BrowserTab.cs` (`Title` / `Icon`, 24–39행)
- **내용**:
  - `BuildCrumbs(path)`가 드라이브 루트 이름을 얻기 위해 `DriveInfo.IsReady` / `VolumeLabel`을 동기 조회합니다.
  - `Status.ShowDrive(path)`가 `DriveInfo.IsReady` / `AvailableFreeSpace` / `TotalSize`를 동기 조회합니다.
  - 드라이브 루트(`C:\`, `Z:\` 등)가 탭에 열려 있으면 `BrowserTab.Title`과 `BrowserTab.Icon`(`ShellInfo.GetIcon(..., exact: true)`)이 바인딩 시 UI 스레드에서 동기 호출됩니다.

### 1-4. 부팅 직후 Windows Shell·네트워크 초기화와 맞물리는 동기 호출

- **위치**:
  - `FileStar/ViewModels/FolderTreeViewModel.cs` (`Build()`, 68–77행)
  - `FileStar/Services/TreePlaces.cs` (`IsNetworkAvailable`, 34행)
  - `FileStar/Platform/ShellInfo.cs` (`LinuxIcon`, 123–134행)
  - `FileStar/Views/MainWindow.xaml.cs` (`Loaded` → `SetGoMenuIcons()`, 118행, 518–529행)
- **내용**:
  - `FolderTreeViewModel.Build()`에서 `DriveInfo.GetDrives()`, `NetworkInterface.GetIsNetworkAvailable()`, `ShellInfo.LinuxIcon`(`SHParseDisplayName("::{B2B4A4D1-...}")` + `SHGetFileInfo`)을 창 표시 전에 동기 호출합니다.
  - `MainWindow.Loaded` 직후 `SetGoMenuIcons()`가 **이동 메뉴를 열기도 전에** 바탕 화면·문서·다운로드 등 특수 폴더(OneDrive로 리디렉션된 경우가 많음)에 대해 `Directory.Exists()` 및 `SHGetFileInfo(exact: true)`를 순차 동기 호출합니다.

---

## 2. Windows 부팅 직후 OS / .NET WPF 환경 요인

두 번째 실행부터는 빠른데 **부팅 직후 첫 실행만 유독 느린 경우** 아래 OS/런타임 요인이 크게 작용합니다.

1. **Windows Defender 실시간 검사 + 미서명 Self-Contained 다수 DLL 로딩**
   - `release/release.ps1`(46행)은 `--self-contained true -p:PublishReadyToRun=true`로 배포합니다.
   - 실행 폴더에 .NET 8 런타임, WPF 네이티브 DLL(`wpfgfx_cor3.dll`, `PresentationNative_cor3.dll`, `D3DCompiler_47_cor3.dll` 등), `e_sqlite3.dll`, `Velopack`, `Anthropic` 등 다수의 DLL이 포함됩니다.
   - 코드 서명(Authenticode)이 없는 앱을 부팅 직후 처음 실행하면 OS 파일 캐시가 비어 있고, Windows Defender(`MsMpEng.exe`)가 로드되는 실행 파일과 DLL을 실시간 스캔해 수 초 이상 지연될 수 있습니다. 두 번째 실행부터는 OS 페이지 캐시와 검사 캐시가 워밍되어 즉시 실행됩니다.

2. **부팅 직후 디스크/CPU 경합 + WPF 초기화 및 대형 XAML 파싱**
   - Windows 시작 프로그램들이 동시에 디스크 I/O를 일으키는 시점에 WPF DirectX/MIL 렌더링 파이프라인 초기화, 대형 `MainWindow.xaml`(약 111KB)·`Controls.xaml`(약 35KB) 파싱, `SqliteNotesStore.Open(notes.db)` 전체 메모 로드가 겹치면 체감 시작 시간이 커집니다.

---

## 3. 정확한 병목 구간 측정 방법 (`FILESTAR_TRACE=1`)

FileStar에는 시작 단계별 경과 시간을 기록하는 `Perf.Log`(`FileStar/Platform/Perf.cs`)가 내장되어 있습니다.

### 측정 절차

1. 사용자 환경 변수에 `FILESTAR_TRACE=1`을 추가합니다.
2. Windows를 재부팅한 뒤 FileStar를 첫 실행합니다.
3. `%TEMP%\FileStar-trace.log`를 열어 각 단계의 밀리초(`ms`) 간격을 확인합니다.

### 로그 판독 기준

로그의 시각은 **프로세스가 시작된 순간부터** 센 밀리초입니다. 따라서 `--- start` 줄의 값 자체가 `Main`에 들어오기 전까지 걸린 시간입니다. 각 실행은 `--- start` 줄로 시작합니다. `이름: N ms` 형식의 줄은 그 단계 하나에 걸린 시간입니다.

| 로그 줄 (순서대로) | 직전 줄과의 간격이 크면 |
|---|---|
| `--- start` (값 자체) | 런타임·WPF·서드파티 DLL 로딩. OS 콜드 캐시, Windows Defender 실시간 검사 |
| `velopack done` | Velopack 시작 처리 |
| `app resources loaded` | `App.xaml` 리소스(테마, `Controls.xaml`) 파싱 |
| `on startup` | WPF `Application.Run` 시작 |
| `notes open: N ms` | SQLite(`notes.db`) 열기와 전체 메모 읽기 |
| `services ready` | `favorites.json` 읽기, 서비스 생성 |
| `view model ready` | `MainViewModel` 생성(`settings.json` 읽기, 하위 ViewModel 생성) |
| `window xaml loaded` | `MainWindow.xaml` 파싱과 컨트롤 생성 |
| `tree build: N ms` | 트리 루트 구성(`DriveInfo.GetDrives`, 고정 폴더, 네트워크·Linux·태그, 셸 아이콘). 이 줄의 시각에서 N을 뺀 값과 `window xaml loaded`의 차이는 레이아웃 적용과 이벤트 연결 시간 |
| `tab check <드라이브> <폴더 이름>: N ms` | 저장된 탭(또는 명령줄로 받은 경로) 하나의 존재 확인. **20 ms 이상인 것만** 기록. 네트워크 공유는 드라이브 대신 `UNC`로 표시 |
| `tabs checked` | 위 탭 확인 전체 |
| `crumbs` / `tree sync` / `folder watch` / `drive space: N ms` | 활성 탭 표시 중 주소 표시줄의 드라이브 이름, 트리 동기 확장, 폴더 감시 시작, 드라이브 여유 공간. **20 ms 이상일 때만** 기록(이동할 때마다 실행되므로) |
| `active tab shown` | 활성 탭 표시 전체 |
| `dual pane shown` | 두 창 보기 복원(켜져 있을 때만) |
| `window built` | 창 생성 완료 |
| `go menu icons: N ms` | `Loaded`의 이동 메뉴 아이콘. 이 줄의 시각에서 N을 빼면 `Loaded` 시점이고, `window built`부터 그 시점까지가 첫 레이아웃 |
| `first frame on screen` | 첫 렌더링. 사이에 끝난 `tree probe`·`load` 이어서 할 일도 UI 스레드를 씀 |

### 판독 시 주의

- **Debug 빌드로 재지 않습니다.** `dotnet run`이나 `bin\Debug` 빌드는 ReadyToRun이 아니라서 JIT 시간이 `window xaml loaded` 등에 크게 더해집니다. 설치본이나 `release\release.ps1`로 만든 실행 파일로 잽니다.
- 설치본은 Velopack 런처(`%LocalAppData%\FileStar\FileStar.exe`)가 `current\FileStar.exe`를 띄우는 구조입니다. 런처가 걸린 시간은 로그에 들어가지 않습니다. 바탕 화면 아이콘을 누른 순간부터 `--- start` 값이 나오기까지의 차이가 크면, 그 차이가 런처 구간입니다.
- `tree probe`, `load`, `icons`의 시간은 백그라운드 작업이 끝난 뒤 UI 스레드에서 이어서 할 일을 기다린 시간까지 포함합니다. UI 스레드가 바쁘면 실제보다 길게 나옵니다.

---

## 4. 개선 방안 (우선순위별)

1. **탭 경로 검증 및 `vm.Start()` 지연/비동기화 (효과 큼)**
   - `window.Show()` 이전에 모든 탭의 `Directory.Exists()`를 호출하지 않고, 저장된 탭 목록으로 먼저 UI를 띄운 뒤 존재 여부 검증 및 비활성 탭 정리를 백그라운드에서 수행합니다.
2. **`Tree.Sync()` 및 `LoadChildren()` 비동기화 (효과 큼)**
   - 부팅 직후 콜드 캐시에서 UI 스레드가 디렉터리 열거와 `MayHaveSubfolders()`에 묶이지 않도록, 트리 초기 확장도 백그라운드에서 하위 폴더를 읽어 반영합니다.
3. **드라이브 정보(`DriveSpaceText`, `RootLabel`, `BrowserTab.Icon`) 및 `LinuxIcon` 비동기 조회**
   - UI 스레드에서는 기본 레이블/캐시 아이콘으로 즉시 표시하고, `DriveInfo` 및 `SHGetFileInfo(exact: true)` 조회는 백그라운드 완료 후 갱신합니다.
4. **`SetGoMenuIcons()` 지연 로딩**
   - `MainWindow.Loaded` 시점이 아니라 사용자가 **이동 메뉴를 처음 열 때(`SubmenuOpened`)** 아이콘을 채우거나 백그라운드에서 프리페치합니다.
5. **환경적 콜드 스타트 완화 (프로세스 진입 전 지연이 큰 경우)**
   - `FILESTAR_TRACE=1` 결과 `--- start` 이전 구간이 대부분이라면 Windows Defender 검사 영향 여부를 설치 폴더 제외 테스트로 확인하고, 장기적으로 코드 서명 또는 경량화(불필요한 리소스/초기 로딩 축소)를 검토합니다.
