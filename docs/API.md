# DK TTS Engine 로컬 HTTP API

**v1.0.0 · Windows x64** | [설치와 서버 설정](../README.md) | [변경 기록](../CHANGELOG.md)

같은 PC에서 실행되는 프로그램이 한국어 문장을 WAV로 받거나 DK TTS Engine의 출력 장치로 재생할 수 있습니다. 두 동작 모두 **`POST http://127.0.0.1:18765/api/tts`**를 사용합니다.

| 원하는 결과 | 요청의 `action` | 성공 응답 |
| --- | --- | --- |
| 호출한 프로그램에서 저장하거나 재생 | `"audio"` 또는 생략 | `200 OK` · WAV 바이너리 |
| DK TTS Engine의 장치에서 재생 | `"play"` | `202 Accepted` · `{"accepted":true}` |

**`202`는 재생 대기열에 등록됐다는 뜻입니다.** 스피커에서 실제로 재생됐는지, 끝까지 재생됐는지는 보장하지 않습니다. 호출 프로그램에서 재생 시점과 완료 여부를 관리하려면 `audio`로 WAV를 받아 직접 재생하세요.

## 1. 첫 요청으로 WAV 저장하기

1. `DK-TTS-Tray.exe`를 열고 사용할 엔진과 화자를 선택합니다. Ppaso와 Supertonic 3는 **모델 관리**에서 먼저 받습니다.
2. **서버 시작**을 누르고 창 상단의 HTTP 포트를 확인합니다. 아래 예제는 기본 포트 `18765`를 사용합니다.
3. 쓰기 가능한 폴더에서 다음 PowerShell 예제를 실행합니다. 스피커로 재생하지 않습니다.

~~~powershell
$uri = 'http://127.0.0.1:18765/api/tts'
$json = @{ text = '안내 말씀드립니다.'; action = 'audio'; speed = 1.0 } | ConvertTo-Json -Compress
$body = [Text.Encoding]::UTF8.GetBytes($json)
$file = Join-Path $PWD ("dk-{0}.wav" -f [guid]::NewGuid())
Invoke-WebRequest -UseBasicParsing -Method Post -Uri $uri -ContentType 'application/json; charset=utf-8' `
    -Body $body -OutFile $file -TimeoutSec 120 -ErrorAction Stop
Get-Item -LiteralPath $file
~~~

포트를 변경했다면 예제의 주소도 바꾸세요. **앱 실행 시 서버 자동 시작**은 다음 실행 시 동작을 정합니다. 체크박스와 포트 변경은 **저장 및 적용**으로 저장합니다. 창의 X를 눌러도 트레이와 서버는 계속 실행됩니다.

## 2. 요청 규격

- 메서드는 `POST`, 경로는 정확히 `/api/tts`입니다. 끝에 `/`나 쿼리 문자열을 붙이지 마세요.
- `Content-Type: application/json; charset=utf-8`로 보내세요. UTF-8 JSON 본문 전체의 한도는 **8,192바이트**입니다.
- 필드 이름과 `action` 값은 대소문자를 구분합니다. 알 수 없는 필드나 중복 필드는 `400` 오류입니다.

| 필드 | 형식 | 규칙 |
| --- | --- | --- |
| `text` | 문자열, 필수 | 줄바꿈을 LF로 통일하고 앞뒤 공백을 제거한 뒤 1~100자입니다. 문자나 숫자가 하나 이상 있어야 합니다. |
| `action` | 문자열, 선택 | `"audio"`가 기본값입니다. 직접 재생할 때만 `"play"`를 지정합니다. |
| `speed` | 숫자, 선택 | Windows와 Supertonic 3는 0.5~2.0, Ppaso는 0.8~1.2입니다. 양 끝값을 포함합니다. |

문장 길이는 .NET의 UTF-16 코드 단위로 셉니다. 문장 안에서 줄바꿈은 허용하지만 탭 등 다른 제어 문자는 허용하지 않습니다. 사용자 발음 사전 적용 후에도 100자를 넘지 않도록 하세요.

### 엔진·화자·속도 선택

`engine`, `speaker`, `volume`, `device`는 HTTP 요청 필드가 아닙니다. 서버가 실행 중일 때 트레이에서 음성 설정을 바꾸면 자동으로 저장되고 적용됩니다. 적용이 끝난 뒤 접수된 요청부터 새 설정을 사용합니다. 이미 대기 중인 요청은 접수 당시 설정을 유지합니다.

`speed`를 보내면 해당 요청에만 적용합니다. 생략하거나 `null`을 보내면 서버 엔진과 저장된 엔진이 같을 때 저장된 속도를 사용합니다. 명령줄에서 다른 엔진으로 서버를 실행한 경우에는 기본 1.0배입니다.

## 3. 성공 응답과 재생

### WAV 받기

~~~json
{"text":"지하 2층 안내입니다."}
~~~

성공하면 `200 OK`와 `Content-Type: audio/wav`가 반환됩니다. 본문은 RIFF/WAVE 형식의 16비트 모노 PCM 음성입니다. JSON이나 Base64 문자열로 변환하지 않고 그대로 저장하세요. 표본화 주파수는 WAV 헤더에서 읽으세요. `data` 청크 뒤에 무결성 확인용 `hash` 청크가 있으므로 PCM을 직접 읽는 경우 `data`의 길이를 따르세요.

### 서버에서 재생하기

아래 예제를 실행하면 **실제로 소리가 납니다.** 시험용 장치와 음량을 먼저 확인하세요.

~~~powershell
$uri = 'http://127.0.0.1:18765/api/tts'
$json = @{ text = '시험 방송입니다. 기계가 생성한 합성 음성입니다.'; action = 'play' } | ConvertTo-Json -Compress
$body = [Text.Encoding]::UTF8.GetBytes($json)
Invoke-RestMethod -Method Post -Uri $uri -ContentType 'application/json; charset=utf-8' -Body $body -TimeoutSec 120
~~~

음성이 준비되고 재생 대기열에 등록되면 `202 Accepted`와 `Content-Type: application/json; charset=utf-8`로 다음 본문이 반환됩니다.

~~~json
{"accepted":true}
~~~

- 재생은 대기열에 등록된 순서대로 진행됩니다. 현재 재생 중인 항목 외에 최대 32건을 기다리게 할 수 있습니다. 같은 문장을 두 번 보내면 각각 재생됩니다.
- 캐시는 같은 합성 조건의 전체 문장 WAV를 재사용합니다. 반복 재생을 생략하지 않습니다. 캐시에 있는 `audio` 요청은 앞선 합성 요청보다 먼저 응답할 수 있습니다.
- v1.0.0은 개별 재생 ID나 완료 조회 API를 제공하지 않습니다. **응답을 받지 못했더라도 `play`를 자동으로 재전송하지 마세요.** 첫 요청이 이미 등록됐다면 중복 방송될 수 있습니다.

## 4. 오류 처리

애플리케이션이 반환하는 오류 본문은 UTF-8 JSON입니다. 예를 들어 빈 문장을 보내면 `400 Bad Request`와 다음 본문을 받습니다.

~~~json
{"accepted":false,"error":"입력 또는 옵션 오류"}
~~~

| HTTP 상태 | 확인할 내용 |
| --- | --- |
| `400` | JSON 문법, 필드 대소문자와 중복, 문장 길이, `action`, 엔진별 속도 범위를 확인합니다. |
| `403` | 주소와 `Host`, 브라우저의 `Origin`을 확인합니다. |
| `404` | `/api/tts` 경로와 불필요한 쿼리 문자열을 확인합니다. |
| `405` | `POST`를 사용합니다. 응답 헤더는 `Allow: POST`입니다. |
| `408` | 요청 본문을 읽는 제한 시간은 5초입니다. 합성 전체의 제한 시간과 구분하세요. |
| `413` | JSON 전체를 UTF-8 기준 8,192바이트 이하로 줄입니다. |
| `415` | 요청의 `Content-Type`을 `application/json`으로 지정합니다. |
| `500` | 트레이 진단에서 합성 오류를 확인합니다. |
| `503` | 엔진 준비 상태, 요청·재생 대기열, 출력 장치 연결을 확인합니다. |

HTTP 상태 코드를 먼저 확인하세요. 연결 거부나 클라이언트 시간 초과, 서버 종료 시에는 JSON 응답 자체가 없을 수 있습니다. 예제의 120초는 클라이언트 대기 한도입니다.

## 5. 서버 관리와 진단

아래 명령은 설치 폴더에서 필요한 것만 실행하세요. 상태 조회와 중지는 HTTP 경로가 아닌 명령줄 기능입니다.

| PowerShell 명령 | 동작 |
| --- | --- |
| `.\DK-TTS-Engine.exe --mode http --port 18765` | 저장된 엔진으로 로컬 서버 시작 |
| `.\DK-TTS-Engine.exe --mode status` | 상주 엔진의 상태를 JSON으로 출력 |
| `.\DK-TTS-Engine.exe --mode play-stop` | 현재 재생만 중지 |
| `.\DK-TTS-Engine.exe --mode queue-clear` | 재생을 기다리는 항목만 제거 |
| `.\DK-TTS-Engine.exe --mode http-stop` | HTTP 서버 중지 |
| `.\DK-TTS-Engine.exe --mode stop` | 상주 엔진 종료 |

`httpPort`가 `null`이면 HTTP 서버가 꺼져 있습니다. `httpEngine`과 `httpSpeaker`는 서버의 기본 엔진과 화자 ID입니다. `httpWaiting`은 HTTP 합성 대기 수, `queued`는 재생 대기 수입니다. `calls`와 `hits`는 실제 합성과 캐시 적중 횟수이며, `playFailures`는 재생 실패 횟수입니다. 트레이까지 닫으려면 트레이 메뉴의 **DK TTS Engine 종료**를 선택하세요.

### 연결 범위

`127.0.0.1`을 사용하세요. 서버는 같은 PC에서만 연결을 받으며 `Host`는 `127.0.0.1:포트`와 일치해야 합니다. `Origin`이 있다면 `http://127.0.0.1:포트`와 정확히 같아야 합니다. 다른 출처의 웹 페이지에서 직접 호출하는 방식은 지원하지 않습니다. 별도의 인증 키가 없으므로 같은 PC의 다른 프로그램도 호출할 수 있습니다.

### 언어별 예제

[PowerShell 7](../examples/http.ps1) · [Node.js](../examples/http.mjs) · [TypeScript](../examples/http.mts) · [PHP CLI](../examples/http.php)

네 예제는 모두 `audio` 요청의 `200` 응답과 WAV 형식을 확인하고 크기를 출력합니다. `play`로 바꿀 때는 응답 처리도 `202`와 JSON에 맞게 변경하세요.

실제 방송에 사용하기 전에 문장과 출력을 검토하세요. 합성 음성임을 알리고 모델별 사용 조건을 준수하세요. 소방·방재 현장에서 단독 경보 수단으로 사용하지 마세요.
