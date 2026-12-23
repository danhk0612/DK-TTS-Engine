# DK TTS Engine HTTP API Reference

**v1.0.1** · Windows x64 · [설치 및 설정](../README.md) · [변경 기록](../CHANGELOG.md)

[요청](#request) · [응답](#responses) · [오류](#errors) · [코드 예제](#examples) · [서버 관리](#operations)

## `POST /api/tts`

`http://127.0.0.1:18765/api/tts`

한국어 텍스트를 합성해 WAV로 반환하거나 서버의 출력 장치에서 재생합니다.

~~~http
POST /api/tts HTTP/1.1
Host: 127.0.0.1:18765
Content-Type: application/json; charset=utf-8

{"text":"안내 말씀드립니다."}
~~~

| 동작 | `action` | 성공 상태 | 응답 본문 |
| --- | --- | --- | --- |
| WAV 받기 | `"audio"` 또는 생략 | [200 OK](#audio) | WAV 바이너리 |
| 서버에서 재생 | `"play"` | [202 Accepted](#play) | `{"accepted":true}` |

| 연결 항목 | 값 |
| --- | --- |
| 기본 URL | `http://127.0.0.1:18765` |
| 포트 | `1024–65535` · 트레이에서 변경 가능 |
| 인증 | 없음 · 같은 PC의 다른 프로그램도 호출 가능 |
| 경로·쿼리 매개변수 | 없음 · 마지막 `/`와 쿼리 문자열을 포함하지 않음 |
| 요청 크기 | UTF-8 JSON 전체 최대 8,192바이트 |
| 본문 수신 제한 | 5초 · 합성 대기 시간은 별도 |

<a id="request"></a>
## 요청

### 헤더

| 이름 | 필수 | 값 |
| --- | :---: | --- |
| `Host` | 예 | `127.0.0.1:18765` · URL과 같은 포트. 일반 HTTP 클라이언트가 자동 설정 |
| `Content-Type` | 예 | `application/json` · 본문 인코딩은 UTF-8 |
| `Origin` | 아니요 | 헤더가 있으면 `http://127.0.0.1:18765`와 일치해야 함 |

포트를 변경하면 URL과 헤더에도 같은 포트를 사용하세요. `localhost` 별칭이나 다른 출처의 웹 페이지에서 직접 호출하는 방식은 지원하지 않습니다.

### JSON 본문

| 필드 | 형식 | 필수 | 기본값 | 허용값 |
| --- | --- | :---: | --- | --- |
| `text` | string | 예 | — | 정규화 후 1~100자, 문자 또는 숫자 1개 이상 |
| `action` | string | 아니요 | `"audio"` | `"audio"`, `"play"` |
| `speed` | number 또는 null | 아니요 | [서버 기본 속도](#speed) | 엔진별 범위 내 숫자 또는 `null` |

- 필드 이름과 `action` 값은 대소문자를 구분합니다. 중복 필드와 미등록 필드는 `400`을 반환합니다.
- `text`는 줄바꿈을 LF로 통일하고 앞뒤 공백을 제거한 뒤 UTF-16 코드 단위로 셉니다. 내부 제어 문자는 LF만 허용합니다. 발음 사전 적용 후에도 100자 이내여야 합니다.
- `engine`, `speaker`, `device`, `volume`은 트레이에서 설정합니다. JSON에 포함하면 `400`을 반환합니다.

<a id="speed"></a>
### `speed` 범위와 우선순위

| 엔진 | 최솟값 | 최댓값 |
| --- | ---: | ---: |
| Windows | 0.5 | 2.0 |
| Ppaso | 0.8 | 1.2 |
| Supertonic 3 | 0.5 | 2.0 |

양 끝값을 포함합니다. 지정한 숫자는 해당 요청에만 적용됩니다. 생략하거나 `null`이면 서버 엔진과 저장된 엔진이 같을 때 저장된 속도, 다를 때 `1.0`을 사용합니다.

<a id="responses"></a>
## 응답

<a id="audio"></a>
### `200 OK` · WAV 반환

~~~json
{"text":"지하 2층 안내입니다.","action":"audio","speed":1.1}
~~~

~~~http
HTTP/1.1 200 OK
Content-Type: audio/wav
Cache-Control: no-store
~~~

| 항목 | 형식 |
| --- | --- |
| 본문 | RIFF/WAVE 바이너리 · 그대로 `.wav` 파일로 저장 |
| 오디오 | 16비트 모노 PCM · 표본화 주파수는 WAV 헤더 참조 |
| 청크 | `data` 뒤에 무결성 확인용 `hash` 청크 포함 · PCM은 `data` 길이만큼만 읽기 |

<a id="play"></a>
### `202 Accepted` · 재생 대기열 등록

~~~json
{"text":"시험 방송입니다. 기계가 생성한 합성 음성입니다.","action":"play"}
~~~

~~~http
HTTP/1.1 202 Accepted
Content-Type: application/json; charset=utf-8
Cache-Control: no-store

{"accepted":true}
~~~

| 필드 | 형식 | 의미 |
| --- | --- | --- |
| `accepted` | boolean | `true`이면 음성이 준비되어 재생 대기열에 등록됨 |

> [!WARNING]
> `202`는 재생 완료를 보장하지 않습니다. 요청 ID와 개별 완료 조회 기능은 없습니다. 응답이 끊긴 `play` 요청을 자동 재시도하면 중복 방송될 수 있습니다. 완료 시점을 직접 관리하려면 `audio`로 받아 호출 프로그램에서 재생하세요.

<a id="errors"></a>
## 오류

빈 문장 `{"text":""}`을 보낸 경우의 응답입니다.

~~~http
HTTP/1.1 400 Bad Request
Content-Type: application/json; charset=utf-8

{"accepted":false,"error":"입력 또는 옵션 오류"}
~~~

| 필드 | 형식 | 의미 |
| --- | --- | --- |
| `accepted` | boolean | 오류 시 `false` |
| `error` | string | 오류 메시지 · 분기 처리에는 HTTP 상태 코드 사용 |

| 상태 코드 | 발생 조건 | 조치 |
| --- | --- | --- |
| `400 Bad Request` | JSON, 필드, 문장 또는 옵션 오류 | 필드 대소문자·중복, 문장 길이, `action`, 속도 범위 확인 |
| `403 Forbidden` | 로컬 주소, `Host` 또는 `Origin` 불일치 | `127.0.0.1`과 실제 포트 사용 |
| `404 Not Found` | 경로 불일치 | `/api/tts`만 사용 |
| `405 Method Not Allowed` | 지원하지 않는 메서드 | `POST` 사용 · 응답 헤더 `Allow: POST` |
| `408 Request Timeout` | 요청 본문 수신 시간 초과 등 | 전송 지연 확인 |
| `413 Content Too Large` | 본문 8,192바이트 초과 | UTF-8 인코딩 후 크기 확인 |
| `415 Unsupported Media Type` | 잘못된 `Content-Type` | `application/json` 지정 |
| `500 Internal Server Error` | 합성 처리 실패 | 트레이 진단 확인 |
| `503 Service Unavailable` | 요청·재생 대기열 포화, 엔진 또는 장치 사용 불가 | 대기열, 모델 상태, 출력 장치 확인 |

연결 거부, 클라이언트 시간 초과, 서버 종료 시에는 HTTP 응답이나 JSON 본문이 없을 수 있습니다.

<a id="examples"></a>
## 코드 예제

### cURL · WAV 저장

Bash 기준입니다. `output.wav`가 있으면 덮어씁니다.

~~~bash
curl --fail --noproxy 127.0.0.1 --max-time 120 \
  -H 'Content-Type: application/json; charset=utf-8' \
  --data '{"text":"안내 말씀드립니다.","action":"audio"}' \
  --output output.wav http://127.0.0.1:18765/api/tts
~~~

<details>
<summary>PowerShell · WAV를 새 파일로 저장</summary>

~~~powershell
$uri = 'http://127.0.0.1:18765/api/tts'
$json = @{ text = '안내 말씀드립니다.'; action = 'audio'; speed = 1.0 } | ConvertTo-Json -Compress
$body = [Text.Encoding]::UTF8.GetBytes($json)
$file = Join-Path $PWD ("dk-{0}.wav" -f [guid]::NewGuid())
Invoke-WebRequest -UseBasicParsing -Method Post -Uri $uri -ContentType 'application/json; charset=utf-8' `
    -Body $body -OutFile $file -TimeoutSec 120 -ErrorAction Stop
Get-Item -LiteralPath $file
~~~

</details>

<details>
<summary>PowerShell · 서버에서 재생 (실제 소리 출력)</summary>

~~~powershell
$uri = 'http://127.0.0.1:18765/api/tts'
$json = @{ text = '시험 방송입니다. 기계가 생성한 합성 음성입니다.'; action = 'play' } | ConvertTo-Json -Compress
$body = [Text.Encoding]::UTF8.GetBytes($json)
Invoke-RestMethod -Method Post -Uri $uri -ContentType 'application/json; charset=utf-8' -Body $body -TimeoutSec 120
~~~

</details>

[PowerShell 7](../examples/http.ps1) · [Node.js](../examples/http.mjs) · [TypeScript](../examples/http.mts) · [PHP CLI](../examples/http.php)

위 네 파일은 `200` 응답의 WAV 형식과 크기를 확인합니다. `play`를 사용하려면 `202`와 JSON을 처리하도록 변경하세요. 예제의 120초는 클라이언트 대기 한도입니다.

<a id="operations"></a>
## 서버 관리

트레이의 **서버 시작**으로 HTTP 서버를 켭니다. **앱 실행 시 서버 자동 시작**과 포트는 **저장 및 적용**으로 저장합니다. 창의 X는 트레이로 숨기며, 완전히 종료하려면 트레이 메뉴에서 **DK TTS Engine 종료**를 선택합니다.

### 명령줄

설치 폴더에서 실행합니다. 아래 기능에는 별도의 HTTP 엔드포인트가 없습니다.

| PowerShell 명령 | 동작 |
| --- | --- |
| `.\DK-TTS-Engine.exe --mode http --port 18765` | 저장된 엔진으로 서버 시작 |
| `.\DK-TTS-Engine.exe --mode status` | 상주 엔진 상태를 JSON으로 출력 |
| `.\DK-TTS-Engine.exe --mode play-stop` | 현재 재생만 중지 |
| `.\DK-TTS-Engine.exe --mode queue-clear` | 재생 대기 중인 항목만 제거 |
| `.\DK-TTS-Engine.exe --mode http-stop` | HTTP 서버 중지 |
| `.\DK-TTS-Engine.exe --mode stop` | 상주 엔진 종료 |

### `status` 주요 필드

| 필드 | 의미 |
| --- | --- |
| `httpPort` | 수신 포트 · `null`이면 HTTP 서버 중지 상태 |
| `httpEngine`, `httpSpeaker` | HTTP 기본 엔진과 화자 ID |
| `httpWaiting`, `queued` | 각각 HTTP 합성 대기 수와 재생 대기 수 |
| `calls`, `hits` | 각각 실제 합성 횟수와 전체 문장 캐시 적중 횟수 |
| `playFailures` | 재생 실패 횟수 |

### 실행 규칙

- **설정 변경** — 서버 실행 중 트레이에서 변경한 음성 설정은 자동 적용됩니다. 적용 이후 접수된 요청부터 새 설정을 사용하며, 대기 중인 요청은 접수 당시 설정을 유지합니다.
- **재생 순서** — 대기열 등록 순서대로 재생합니다. 재생 중인 항목 외에 최대 32건까지 대기할 수 있습니다.
- **캐시** — 같은 합성 조건의 전체 문장 WAV를 재사용합니다. 캐시에 적중한 `audio` 응답은 앞선 합성 요청보다 먼저 도착할 수 있습니다. 같은 `play` 요청을 반복하면 매번 재생 대기열에 등록됩니다.

실제 방송 전에 출력 내용을 검토하고 합성 음성임을 알리세요. 모델별 사용 조건을 준수하고 소방·방재 현장에서 단독 경보 수단으로 사용하지 마세요.
