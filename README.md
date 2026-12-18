# copypaste

같은 Tailscale 계정의 Mac · Windows 기기끼리 **파일·이미지·텍스트를 복사(`⌘C` / `Ctrl+C`)하면 다른 기기에 자동으로 동기화되고, 용량이 큰 항목은 Tailscale 전용 공유 링크로 바로 전달**되는 초경량 트레이 앱입니다.

> **바로 다운로드:** [최신 릴리스(Releases)](../../releases/latest)에서 **macOS(`.dmg`)** 와 **Windows(`-setup.exe` / 포터블 `.zip`)** 를 받을 수 있습니다.

## 어떻게 동작하나요?

Apple 공통 클립보드처럼 **Windows ↔ Mac ↔ Mac** 사이에서 복사 즉시 다른 기기 클립보드로 동기화됩니다. 대용량 파일·이미지·긴 텍스트는 클립보드에 부담을 주지 않도록 **Tailscale HTTPS 링크로 자동 전환**됩니다.

| 복사한 항목 | 내 기기에서 붙여넣기 | 다른 온라인 기기에서 바로 붙여넣기 (`⌘V` / `Ctrl+V`) |
| --- | --- | --- |
| **텍스트 (256 KB 이하)** | 원본 텍스트 그대로 유지 | **원본 텍스트가 바로 붙여넣어짐** (공유 목록 페이지에도 등록) |
| **긴 텍스트 (256 KB 초과)** | 원본 텍스트 그대로 유지 | **공유 링크**가 자동으로 들어감 → 열면 원클릭 복사·다운로드 |
| **이미지 · 스크린샷 (5 MB 이하)** | 이미지 앱 → 이미지 / 텍스트 칸 → 링크 | **이미지가 바로 붙여넣어짐** (텍스트 칸에는 공유 링크) |
| **큰 이미지 (5 MB 초과)** | 이미지 앱 → 이미지 / 텍스트 칸 → 링크 | **공유 링크**가 자동으로 들어감 → 열면 미리보기·복사·다운로드 |
| **파일 · 폴더** | Finder / 탐색기 → 파일 / 텍스트 칸 → 링크 | **다운로드 링크**가 자동으로 들어감 (폴더는 실시간 ZIP) |

- **원본 그대로 전송**: 파일은 따로 복사해 두지 않고 원본 경로만 기억했다가 내려받는 순간 전송합니다.
- **24시간 자동 만료**: 링크는 24시간 뒤 만료되며, 같은 항목을 다시 복사하면 기존 링크가 연장됩니다.
- **최근 공유 페이지**: `https://<내 기기>.ts.net:8765/` 에서 최근 공유 목록을 언제든 다시 열 수 있으며, 모바일 등 Copypaste가 설치되지 않은 같은 계정 기기에서도 브라우저로 바로 접근할 수 있습니다.

---

## 빠른 시작 (처음 쓰는 분용)

### 1단계. Tailscale 준비 (최초 1회)

1. 파일을 주고받을 모든 기기에 [Tailscale](https://tailscale.com/download)을 설치하고 **같은 사용자 계정**으로 로그인합니다.
   - 태그된 기기(소유 계정 없음)에서는 보안상 동작하지 않습니다.
2. [Tailscale 관리 화면 → DNS 설정](https://login.tailscale.com/admin/dns)에서 **MagicDNS**와 **HTTPS Certificates**를 켭니다.
   - 켜져 있지 않아도 앱을 실행하면 메뉴 막대/시스템 트레이가 켜는 주소를 안내해 줍니다.

### 2단계. Copypaste 설치

관리자 권한은 필요 없습니다.

#### macOS (macOS 13 이상 · Apple Silicon / Intel)

1. [Releases](../../releases/latest)에서 `Copypaste-<버전>.dmg` 를 받아 엽니다.
2. **Copypaste 아이콘을 응용 프로그램(`Applications`) 폴더로 끌어다 놓습니다.**
3. 응용 프로그램 폴더에서 Copypaste를 실행합니다.
4. 처음 실행 시 "확인되지 않은 개발자" 경고가 뜨면(Apple 공증 미적용) 한 번만 허용해 주세요:
   - **시스템 설정 → 개인정보 보호 및 보안** 아래쪽 `Copypaste` 항목의 **그래도 열기** 클릭
   - 또는 터미널에서 `xattr -dr com.apple.quarantine /Applications/Copypaste.app` 실행 후 다시 열기

> **macOS 권한 안내**
> - 문서·데스크탑·다운로드 폴더 파일을 처음 공유할 때 폴더 접근 허용을 묻습니다. 허용해야 해당 폴더 파일을 보낼 수 있습니다.
> - 복사할 때마다 "붙여넣기 허용"이 뜬다면 **시스템 설정 → 개인정보 보호 및 보안 → 다른 앱에서 붙여넣기**에서 Copypaste를 **허용**으로 바꾸세요.

#### Windows (Windows 10 1903+ / Windows 11 · x64 / ARM64)

Windows 기본 내장 `.NET Framework 4.8`을 사용하므로 별도 런타임 설치가 필요 없습니다.

1. [Releases](../../releases/latest)에서 **`Copypaste-<버전>-windows-setup.exe`** 를 받아 실행합니다.
   - 관리자 권한(UAC) 없이 `%LOCALAPPDATA%\Programs\Copypaste` 에 설치됩니다.
   - 설치 없이 쓰고 싶다면 **`Copypaste-<버전>-windows.zip`** 의 `Copypaste.exe` 를 원하는 폴더에 풀어 바로 실행해도 됩니다.
2. 처음 실행 시 Windows SmartScreen 경고가 뜨면(코드 서명 미적용) **추가 정보 → 실행**을 누릅니다.

### 3단계. 바로 사용해 보기

앱이 켜지면 상단 메뉴 막대(macOS) 또는 작업 표시줄 오른쪽 시스템 트레이(Windows)에 **링크 아이콘**이 생깁니다.

1. 아무 파일·스크린샷·텍스트를 `⌘C` / `Ctrl+C` 로 복사합니다. (공유·전송되면 아이콘이 잠시 ✓ 로 바뀝니다.)
2. 다른 Mac/Windows 기기에서도 Copypaste가 실행 중이라면 아이콘이 잠시 ↓ 로 깜빡이며 **클립보드에 자동 반영**되므로, 그대로 `⌘V` / `Ctrl+V` 하면 바로 붙여넣어집니다.
   - 256 KB 이하 텍스트·5 MB 이하 이미지는 **원본 그대로**, 큰 텍스트·큰 이미지·파일은 **공유 링크**로 전달됩니다.
3. 모바일이나 Copypaste가 꺼진 기기에서는 브라우저로 `https://<기기>.ts.net:8765/` 를 열어 최근 항목을 바로 확인·복사·다운로드할 수 있습니다.

> **팁 (CLI / `curl`)**: 텍스트·이미지 링크를 브라우저로 열면 미리보기·복사 페이지가 뜨고, `curl` 같은 도구로 요청하거나 `?raw=1` 을 붙이면 원본 `text/plain` / `image/png` 를 바로 받을 수 있습니다. `?download=1` 을 붙이면 항상 파일로 다운로드됩니다.

---

## 메뉴 막대 / 시스템 트레이

링크 아이콘을 누르면 아래 기능을 쓸 수 있습니다.

- **최근 공유 (누르면 링크만 복사)**: 최근 8개 항목을 표시하며, 클릭하면 링크 텍스트만 클립보드에 복사합니다.
- **다른 기기와 클립보드 자동 동기화**: 같은 Tailscale 계정의 온라인 기기 간 자동 동기화를 켜거나 끕니다 (기본 켜짐).
- **일시 정지**: 클립보드 감지와 원격 동기화 송수신을 잠시 멈춥니다.
- **공유 목록 페이지 열기**: `https://<기기>.ts.net:8765/` 를 브라우저에서 엽니다.
- **모든 공유 링크 끊기**: 생성된 모든 링크와 임시 텍스트·이미지 데이터를 즉시 삭제합니다.
- **로그인 시 자동 실행**: OS 로그인 시 자동 시작을 켜거나 끕니다.
- **업데이트 확인… / 업데이트 가능 (vX.Y.Z 설치…)**: GitHub Releases에서 새 버전을 확인하고 SHA-256 검증 후 원클릭으로 자동 업데이트·재시작합니다.
- **Copypaste 제거…**: 자동 실행, `tailscale serve` 설정, 공유 목록, 로그, 앱까지 한 번에 정리합니다.

---

## 업데이트 및 제거

| 구분 | macOS | Windows |
| --- | --- | --- |
| **업데이트** | 메뉴 막대 → **업데이트 확인…** (원클릭 자동 업데이트) 또는 새 DMG를 `Applications`에 끌어다 놓고 **대치** | 시스템 트레이 → **업데이트 확인…** (원클릭 자동 업데이트) 또는 새 `Copypaste-<버전>-windows-setup.exe` 실행 |
| **제거** | 메뉴 막대 → **Copypaste 제거…** (또는 `copypaste --uninstall`) | 시스템 트레이 → **Copypaste 제거…**, Windows **설정 → 앱**, 또는 `Copypaste.exe --uninstall` |

> 앱 파일만 수동으로 지우면 `tailscale serve` 설정이 남을 수 있으므로 가급적 위 제거 기능을 사용해 주세요.

---

## 문제 해결

아이콘이 **⚠︎** 로 바뀌면 메뉴 맨 위에 원인이 표시됩니다. 상세 로그는 메뉴의 **로그 보기**에서 확인할 수 있습니다.
- macOS 로그: `~/Library/Logs/copypaste.log`
- Windows 로그: `%LOCALAPPDATA%\Copypaste\copypaste.log`

| 증상 | 해결 방법 |
| --- | --- |
| `"HTTPS/Serve를 켜야 합니다"` | 안내된 `login.tailscale.com` 주소를 열어 tailnet HTTPS/Serve를 켭니다 (Windows는 메뉴 항목 클릭으로 바로 열림) |
| `"포트 8765를 다른 tailscale serve 설정이 쓰고 있습니다"` | 아래 **고급 설정**에서 `port`를 다른 번호(예: `9000`)로 바꾼 뒤 앱 재시작 |
| `"Tailscale에 로그인되어 있지 않거나 꺼져 있습니다"` | Tailscale 앱을 실행하고 사용자 계정으로 로그인 |
| 링크는 생기는데 다른 기기에서 `403` | 접속하려는 기기가 **같은 Tailscale 계정**으로 로그인되어 있는지 확인 |

---

## 보안 및 안전장치

### 누가 접근할 수 있나요?
- 서버는 `127.0.0.1` 로컬에만 열리고 외부에는 `tailscale serve`(tailnet 전용)로만 노출됩니다(인터넷 공개 Funnel 미사용).
- 모든 요청에서 `Tailscale-User-Login` 헤더가 이 기기의 소유 계정과 일치하는지 확인합니다. 같은 tailnet의 다른 사용자, 공유 기기, 태그 기기는 모두 `403`으로 차단됩니다.
- `Host` 헤더 검증(DNS 리바인딩 차단)과 `tailscale serve`만 아는 무작위 비밀 경로 검증(같은 기기의 로컬 포트 직접 접근·헤더 위조 차단)을 통과해야 합니다.
- 링크 토큰은 약 130비트 암호학적 난수이며, 동시 연결 수(32개)와 요청 헤더 타임아웃(10초) 상한이 적용됩니다.
- 텍스트·이미지 뷰어 HTML은 이스케이프 처리 및 요청별 무작위 CSP nonce를 사용합니다.

### 무엇이 공유에서 제외되나요?
- **민감한 폴더·파일**: `~/.ssh`, `~/.aws`, `~/.gnupg`, macOS 키체인, Windows 자격 증명/DPAPI 보호 폴더, `.env`, `*.pem`, `*.ppk`, 개인 키 형식의 `*.key` 등은 링크를 만들지 않습니다. 홈 폴더 전체, `~/Library`, `AppData`, `C:\Windows` 같은 상위 폴더도 차단됩니다.
- **심볼릭 링크·정션**: 실제 경로로 풀어서 검사하며, 다운로드 시점 및 폴더 ZIP 생성 시에도 민감 파일과 심볼릭 링크를 제외합니다.
- **비밀번호 관리자 & 개인 키 텍스트**: 비밀번호 관리자의 기록 금지 마커(macOS `org.nspasteboard.*`, Windows `ExcludeClipboardContentFromMonitorProcessing` / `CanIncludeInClipboardHistory` / `Clipboard Viewer Ignore`)와 PEM 개인 키 블록(`-----BEGIN ... PRIVATE KEY-----`)이 포함된 텍스트는 공유하지 않습니다.
- **클립보드 안전장치**: Windows 잘라내기(`Ctrl+X`), 앱 고유 포맷이 읽기 불가한 객체, 읽는 도중 바뀐 클립보드는 건드리지 않습니다. 텍스트 복사는 로컬 클립보드를 덮어쓰지 않습니다.

### 알고 써야 하는 것
- 위 예외를 제외한 복사 항목은 24시간 동안 같은 Tailscale 계정의 기기에서 열 수 있습니다. 기기를 분실하면 Tailscale 관리 화면에서 즉시 제거하고, 메뉴의 **모든 공유 링크 끊기** 또는 **일시 정지**를 사용하세요.
- 텍스트(최대 10MB)·이미지(최대 50MB)는 사용자 전용 권한(`0600` / 현재 사용자 ACL)으로 로컬 `blobs/`에 보관되며 최대 100개까지만 유지되고 만료·삭제 시 정리됩니다.
- Tailscale HTTPS 인증서는 공개 인증서 투명성(CT) 로그에 기기 도메인 이름(`<기기>.<tailnet>.ts.net`)이 기록됩니다(이름만 기록되며 외부 접속 불가).
- 릴리스 바이너리는 무료 배포용 비공증/미서명 빌드입니다. 릴리스의 `SHA256SUMS.txt`로 무결성을 확인하거나 아래 안내대로 소스에서 직접 빌드할 수 있습니다.

취약점은 GitHub의 비공개 보안 제보(**Security → Report a vulnerability**)로 알려 주세요.

---

## 고급 설정

값을 변경한 뒤 앱을 종료했다가 다시 실행하면 적용됩니다. 환경 변수(`COPYPASTE_PORT`, `COPYPASTE_LOCAL_PORT`, `COPYPASTE_TTL_HOURS`)가 설정되어 있으면 최우선으로 적용됩니다.

- **macOS**: `defaults write com.copypaste.agent ttlHours -int 2`
- **Windows**: `reg add HKCU\Software\Copypaste /v ttlHours /t REG_DWORD /d 2 /f`

| 키 | 기본값 | 설명 |
| --- | --- | --- |
| `port` | `8765` | tailnet에 노출되는 HTTPS 포트 |
| `localPort` | `48765` | 로컬 `127.0.0.1` HTTP 서버 포트 |
| `ttlHours` | `24` | 공유 링크 유지 시간 (최소 `0.1`) |
| `syncEnabled` | `1` (켜짐) | 다른 기기와 클립보드 자동 동기화 (`COPYPASTE_SYNC=0`으로 비활성화 가능) |

---

## 소스에서 빌드 및 릴리스

### macOS
```bash
# 빌드 후 /Applications 설치 및 실행 (Xcode 명령줄 도구 필요)
bash install.sh

# 배포용 DMG 생성 (dist/Copypaste-<버전>.dmg)
bash scripts/make-dmg.sh
```

### Windows
```powershell
# 빌드 + 통합 테스트 + 포터블 ZIP + Inno Setup 설치 파일 생성 (.NET SDK 필요)
pwsh -File windows/build.ps1
```

### GitHub Actions CI & Releases 자동 배포
- **CI** ([.github/workflows/ci.yml](.github/workflows/ci.yml)): `main` 푸시 및 PR마다 macOS 빌드와 Windows 빌드·통합 테스트(`Copypaste.Tests`)를 자동 실행합니다.
- **Release** ([.github/workflows/release.yml](.github/workflows/release.yml)): `v*` 태그(예: `git tag v1.2.0 && git push origin v1.2.0`)를 푸시하거나 Actions 탭에서 **Release** 워크플로를 수동 실행하면 `Copypaste-<버전>.dmg`, `Copypaste-<버전>-windows-setup.exe`, `Copypaste-<버전>-windows.zip`, `SHA256SUMS.txt`가 Releases 탭에 함께 배포됩니다.

## 자원 사용

대기 중 CPU 사용량은 0%에 가깝습니다(macOS는 0.4초 간격 경량 확인, Windows는 `AddClipboardFormatListener` 이벤트 기반). 파일은 1MB 청크로 스트리밍해 대용량 파일 전송 시에도 메모리가 늘지 않으며, 폴더는 임시 파일 없이 실시간 ZIP으로 전송합니다. 로그는 1MB를 넘으면 자동으로 정리됩니다.

## 라이선스

[MIT](LICENSE)
