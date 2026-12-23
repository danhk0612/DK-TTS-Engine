# DK TTS Engine

Windows x64에서 한국어 안내 문장을 WAV로 만들고 재생하는 상주형 음성 합성 프로그램입니다. 트레이에서 설정을 관리하고, 명령줄이나 로컬 HTTP로 다른 프로그램과 연동할 수 있습니다. 같은 조건으로 요청한 전체 문장의 WAV를 재사용합니다.

**1.1.0 · [GitHub Release](https://github.com/danhk0612/DK-TTS-Engine/releases/tag/v1.1.0)**  |  [설치 및 설정](docs/USAGE.md)  |  [HTTP API 문서](docs/API.md)  |  [변경 기록](CHANGELOG.md)  |  [MIT 라이선스](LICENSE)

[개발 인계 및 실사용 오류 기록](START_HERE.md) · [1.1.0 이후 개발 계획](docs/ROADMAP.md)

## Windows x64 다운로드

| 배포판 | 시작 방법 |
| --- | --- |
| [설치형 ZIP](https://github.com/danhk0612/DK-TTS-Engine/releases/download/v1.1.0/DK-TTS-Setup.zip) | 전체 압축을 풀고 payload.zip을 그대로 둔 채 DK-TTS-Setup.exe를 실행합니다. |
| [무설치형 ZIP](https://github.com/danhk0612/DK-TTS-Engine/releases/download/v1.1.0/DK-TTS-Portable.zip) | 쓰기 가능한 새 폴더에 전체 압축을 풉니다. |

두 판 모두 **DK-TTS-Tray.exe**를 실행합니다. 코드 서명이 없는 정식 배포판입니다. [SHA-256 목록](https://github.com/danhk0612/DK-TTS-Engine/releases/download/v1.1.0/SHA256SUMS.txt)과 다운로드 파일의 해시를 대조하세요. 기존 버전을 종료하고 새 폴더를 사용하세요.

### 기존 버전에서 업데이트하기

1. 이전 버전의 서버 자동 시작을 끄고 저장한 뒤 트레이에서 종료합니다. 기존 폴더는 새 버전의 동작을 확인할 때까지 보관하세요.
2. 새 폴더에서 실행하고 **모델 관리 → 가져오기**로 이전 실행 폴더를 선택하세요. 모델마다 따로 가져옵니다. Ppaso는 Python과 wheel을 다시 내려받습니다.
3. 엔진과 화자, 서버 접근 권한을 확인하고 **저장 및 적용**을 누릅니다. 1.0.1 설정은 첫 저장 시 분리됩니다. 구버전 복귀 전 [설정 이전과 복귀 안내](docs/USAGE.md)를 확인하세요.

### 클라우드와 문장 가공

**통합 설정**에서 ElevenLabs와 OpenAI를 연결해 음성을 합성할 수 있습니다. 클라우드 사용은 선택 사항이며 외부로 문장이 전송되고 비용이 발생할 수 있습니다. HTTP 호출에는 별도 권한과 허용할 음성 조합을 설정하세요. Codex CLI로 문장을 가공하려면 별도로 설치하고 로그인한 뒤 결과를 검토하세요.

### 로컬 서버와 트레이

**서버 시작**은 현재 설정을 저장하고 서버를 켭니다. **서버 중지**는 서버만 끕니다. **앱 실행 시 서버 자동 시작**은 다음 실행 때의 동작입니다. 체크박스와 포트 변경은 **저장 및 적용**으로 저장합니다.

서버가 켜져 있으면 엔진, 화자, 속도, CPU 스레드, 재생 장치와 음량을 변경한 뒤 약 0.3초 후 자동으로 저장과 적용을 시작합니다. 적용 완료 후 다음 요청부터 사용합니다. 요청에서 지정한 속도는 기본값보다 우선합니다. 창의 X는 트레이로 숨기며 트레이 메뉴의 **DK TTS Engine 종료**로 완전히 종료합니다.

### 음성 선택과 업데이트

- PC에 설치된 Windows 한국어 음성을 사용하거나 **모델 관리**에서 Ppaso 또는 Supertonic 3를 받으세요. 두 모델의 가중치는 ZIP에 포함하지 않습니다.
- 다운로드 전 출처와 조건을 확인하세요. Ppaso는 전용 Python과 필수 구성 요소를 함께 받으며 Microsoft VC v14 x64 런타임이 필요합니다. Supertonic 3는 [OpenRAIL-M 원문](https://huggingface.co/Supertone/supertonic-3/blob/main/LICENSE)을 확인하고 동의한 후 사용하세요. 기계 생성 음성임을 명확히 알리세요.
- **두 모델 업데이트 확인**을 누른 뒤 호환되는 변경이 있으면 해당 모델의 **업데이트**를 선택합니다. 새 저장소나 형식 및 약관 변경은 별도 검토가 필요합니다. 이전 모델 폴더는 유지됩니다.
- 다운로드나 업데이트 후 트레이 메뉴에서 프로그램을 종료하고 다시 실행한 뒤 엔진을 선택해 **저장 및 적용**을 누릅니다. 자세한 조건은 PACKAGE.md와 THIRD_PARTY_NOTICES.md에 있습니다.

실제 방송 전 출력을 검토하세요. 소방·방재 현장에서 단독 경보 수단으로 사용하지 마세요.

## 소스에서 Lite 빌드하기

![Windows 한국어 음성을 선택한 DK TTS Engine Lite 설정 창](docs/lite.png)

이 저장소만으로 실행하려면 Lite 구성을 사용하세요. Windows x64, .NET 10 SDK, PowerShell 7, Windows에서 사용할 수 있는 한국어 음성이 필요합니다. 첫 빌드에는 NuGet 패키지 또는 해당 패키지가 들어 있는 로컬 캐시가 필요합니다.

저장소 루트에서 다음 명령을 실행하세요. 새 전용 폴더에 엔진과 트레이를 함께 게시합니다. 다른 버전이 실행 중이라면 먼저 트레이 메뉴에서 종료하세요.

~~~powershell
$ErrorActionPreference = 'Stop'
$out = './publish/lite'
if (Test-Path $out) { throw '비어 있는 새 경로를 지정하세요.' }
./assets/New-DkIcon.ps1
foreach ($project in 'src', 'tray') {
    dotnet publish $project -c Release -r win-x64 --self-contained true -o $out
    if ($LASTEXITCODE) { throw "$project 빌드 실패" }
}
'Lite' | Set-Content "$out/edition.txt" -Encoding ascii
$exe = "$out/DK-TTS-Engine.exe"
& $exe --version
& $exe --mode voices
~~~

버전에 `Lite`가 표시되고 한국어 음성이 한 개 이상 나오는지 확인하세요. 목록이 비어 있으면 Windows에서 한국어 음성 설치 상태를 확인하세요. `edition.txt`가 없으면 Full 구성으로 인식해 이 저장소에 없는 모델을 찾습니다.

### WAV 생성

같은 PowerShell 창에서 다음 명령을 실행합니다. 스피커로 재생하지 않고 현재 폴더에 WAV를 저장합니다. 기존 파일과 겹치지 않는 이름을 사용하세요.

~~~powershell
& $exe --mode render --engine windows --speaker 0 --text '안내 말씀드립니다.' --output ./sample.wav
& $exe --mode status
& $exe --mode stop
~~~

### 트레이

`publish/lite/DK-TTS-Tray.exe`를 열어 음성, 속도, 출력 장치와 음량을 선택하고 **저장 및 적용**을 누릅니다. **통합 설정**에서 발음 사전과 캐시를 관리할 수 있습니다. 창을 닫으면 트레이에 남습니다. 완전히 종료하려면 트레이 아이콘의 오른쪽 메뉴에서 **DK TTS Engine 종료**를 선택하세요.

설정과 음성 파일은 `%LOCALAPPDATA%\DK TTS Engine` 아래에 남습니다. 설치형과 무설치형은 같은 Windows 계정에서 설정과 캐시를 공유합니다. 1.1에서 분리한 설정은 1.0.1과 동기화되지 않습니다.

### 로컬 HTTP

[HTTP API 연동 가이드](docs/API.md)에서 WAV 저장, 서버 재생, 요청 필드, 오류 코드와 진단 방법을 확인하세요.

~~~powershell
& $exe --mode http --engine windows --port 18765
./examples/http.ps1 -Text '안내 말씀드립니다.'
& $exe --mode stop
~~~

`POST http://127.0.0.1:18765/api/tts`에 UTF-8 JSON을 보냅니다. 아래 요청은 HTTP 200과 WAV 데이터를 반환합니다. 같은 PC의 다른 프로그램도 호출할 수 있으므로 필요한 동안만 켜 두세요.

~~~json
{"text":"안내 말씀드립니다.","action":"audio"}
~~~

[PowerShell](examples/http.ps1) · [JavaScript](examples/http.mjs) · [TypeScript](examples/http.mts) · [PHP](examples/http.php)

## 제공 범위와 제한

- 공개 소스 트리에는 음성 모델, 외부 사전, Ppaso 참조 구현과 연동 작업자, 외부 런타임, 설치 키트 및 내부 시험 자료를 포함하지 않습니다. 모델 관리 기능을 사용하려면 위의 Release ZIP을 받으세요. [파이프 예제](examples/pipe.cs)는 Ppaso 구성이 필요합니다. [배치 예제](examples/render.cmd)에는 Lite 엔진 실행 파일 경로를 첫 번째 인수로 전달하세요.
- 트레이만 별도 폴더에 빌드하면 엔진을 찾지 못합니다. 위의 동일 폴더 게시 절차를 따르세요. 내부 예문 파일을 읽는 시험 모드는 공개 소스만으로 실행할 수 없습니다.
- 생성물은 기계 합성 음성입니다. 안내에 사용하기 전 문장과 실제 출력을 검토하세요. 소방설비 적합성 평가를 받지 않았으며 단독 경보 수단으로 사용하지 마세요.

## 라이선스

DK 자체 작성 코드에는 [MIT 라이선스](LICENSE)를 적용합니다. 외부 모델·사전·음성·라이브러리·상표·결과물에 관한 권한은 별도입니다. 사용 및 배포 전에 [System.Speech](https://www.nuget.org/packages/System.Speech/10.0.16), [sherpa-onnx](https://www.nuget.org/packages/org.k2fsa.sherpa.onnx/2.0.4)와 실제 음성 공급자의 조건을 확인하세요.
