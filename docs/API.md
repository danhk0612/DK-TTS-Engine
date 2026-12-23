# DK TTS Engine HTTP API Reference

**v1.1.0** · Windows x64 · [설치 및 설정](USAGE.md) · [변경 기록](../CHANGELOG.md)

[목록 조회](#catalog) · [상태](#status) · [실시간 전송](#stream) · [합성 요청](#request) · [응답](#responses) · [오류](#errors) · [코드 예제](#examples) · [서버 관리](#operations)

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
| 인증 | 로컬은 동작별 설정(기본 키 없이 허용) · 클라우드는 DK 접근 키와 동작별 허용 필요 |
| 경로·쿼리 매개변수 | 없음 · 마지막 `/`와 쿼리 문자열을 포함하지 않음 |
| 요청 크기 | UTF-8 JSON 전체 최대 8,192바이트 |
| 수신 범위 | 기본 HTTP 루프백 또는 선택한 IP의 HTTPS 단일 주소 |
| IP 정책 | 실제 연결 주소 기준 · 차단 우선, 다음 허용, 미등록은 루프백만 허용 |
| 호출 제한 | 서버 전체 최근 60초 기준 · 기본 0(해제), 최대 6000회 |
| 본문 수신 제한 | 5초 · 합성 대기 시간은 별도 |

<a id="catalog"></a>
## 목록 조회

**통합 설정 → 로컬 API → 엔진·모델·화자 목록 조회 허용** 후 저장합니다. 기본값은 차단이며 상태 조회와 별도입니다. GET 요청에는 본문과 쿼리 매개변수가 없습니다. 응답은 `200 application/json`입니다.

~~~http
GET /api/engines HTTP/1.1
Host: 127.0.0.1:18765
Authorization: Bearer <로컬 전용 키>
~~~

| 경로 | `items[]` 필드 | 의미 |
| --- | --- | --- |
| `GET /api/engines` | `id`, `label`, `selected`, `available`, `minSpeed`, `maxSpeed` | 패키지의 엔진과 속도 범위. selected는 기본 로컬 엔진 |
| `GET /api/models` | `engine`, `id`, `revision`, `selected` | 설치된 로컬 모델과 설정한 클라우드 모델. 다운로드 리비전을 확인할 수 없으면 null |
| `GET /api/voices` | `engine`, `id`, `label`, `selected` | 한국어 Windows 음성, 로컬 모델의 화자와 설정한 클라우드 화자. id는 문자열 |

`available`은 로컬 모델 파일 등록 여부 또는 클라우드 모델·화자 설정 여부입니다. Windows는 `null`입니다. 실제 합성 성공과 API 권한을 보장하지 않습니다. 화자 응답의 최상위 `windowsError`가 true이면 Windows 음성 열거에 실패했으며 나머지 목록은 사용할 수 있습니다.

클라우드 전용 모드에서는 로컬 항목이 제외됩니다. 클라우드는 기본 조합과 추가 허용 조합을 표시합니다. OpenAI 항목은 OpenAI HTTP 동작을 하나 이상 허용했을 때만 표시됩니다. 조회 중 외부 공급자를 호출하지 않습니다. 클라우드 화자의 `models` 배열은 해당 화자로 요청할 수 있는 모델 ID 목록입니다. `selected`는 기본 선택을 나타냅니다.

~~~json
{"items":[{"engine":"elevenlabs","id":"example-model","revision":null,"selected":true}]}
~~~

<a id="status"></a>
## `GET /api/status`

통합 설정 → 로컬 API에서 상태·응답 확인을 허용하고 **저장 및 적용**을 누르세요. 기본값은 차단입니다. 클라우드 전용 모드에서도 로컬 전용 키가 필요합니다. 요청 본문은 없습니다.

~~~http
GET /api/status HTTP/1.1
Host: 127.0.0.1:18765
Authorization: Bearer <로컬 전용 키>
~~~

**200 OK** · `application/json`

~~~json
{"version":"1.1.0","cloudOnly":false,"engine":"ppaso","waiting":0}
~~~

| 필드 | 형식 | 설명 |
| --- | --- | --- |
| `version` | string | 실행 중인 서버 버전 |
| `cloudOnly` | boolean | 클라우드 전용 여부 |
| `engine` | string | HTTP 기본 엔진. 전용 모드에서는 `cloud-only` |
| `waiting` | integer | 처리 시작을 기다리는 HTTP 합성 작업 수 |

상태 조회에는 IP 정책과 분당 한도도 적용됩니다. 성공 응답은 공급자 연결·모델 준비·스피커 상태를 보장하지 않습니다.

## `GET /api/health`

상태 조회와 같은 권한 및 로컬 전용 키를 사용합니다. HTTP 서버의 응답 여부만 확인합니다. 성공 시 `200 application/json`을 반환합니다.

~~~json
{"status":"ok"}
~~~

<a id="stream"></a>
## `POST /api/tts/stream`

ElevenLabs는 **통합 설정 → 서버 → 실시간 PCM 전송 허용**, OpenAI는 **통합 설정 → OpenAI → 실시간 PCM 전송**을 켜고 저장합니다. 기본 차단이며 WAV 반환이나 스피커 재생과 독립된 권한입니다. 공급자로 문장이 전송되며 비용이 발생할 수 있습니다.

~~~http
POST /api/tts/stream HTTP/1.1
Host: 127.0.0.1:18765
Authorization: Bearer <DK 접근 키>
Content-Type: application/json

{"engine":"elevenlabs","text":"시험 방송입니다.","speed":1.0}
~~~

| 필드 | 조건 |
| --- | --- |
| `engine` | 필수. `"elevenlabs"` 또는 `"openai"` |
| `model`, `voice` | 각각 선택. [허용된 조합](#selection)의 문자열 ID |
| `text` | 필수. 문장 전체 1~100자 |
| `speed` | 선택. 0.70~1.20, 소수점 둘째 자리까지 |
| `action`, `fallback` | 생략하거나 각각 `"audio"`, `"none"`만 사용 |

~~~http
HTTP/1.1 200 OK
Content-Type: audio/pcm; rate=24000; channels=1
X-DK-TTS-Format: s16le
Transfer-Encoding: chunked
~~~

- WAV 헤더가 없는 24 kHz 모노 PCM16입니다. 부호 있는 리틀 엔디언 샘플 1개가 2바이트입니다. 클라이언트는 응답 전체를 기다리지 않고 읽습니다. 수신 조각이 홀수 바이트이면 마지막 1바이트를 다음 조각과 합칩니다.
- 신규 합성 시 40ms(1,920바이트) 분량이 모일 때마다 전송하고 마지막 잔여분을 보냅니다. HTTP 수신 단위는 다를 수 있습니다. 캐시 적중 시 완성된 WAV에서 PCM만 반환합니다. 디스크 캐시 설정은 일반 합성과 공유합니다.
- 첫 전송 전 오류는 JSON으로 반환합니다. 전송 중 권한 철회나 수신 오류가 확인되면 연결을 중단합니다. HTTP 200만으로 완료를 판정하지 마세요. 중단 시 미완성 데이터를 버리고 자동 재시도를 피하세요.
- 스트림 요청은 개별 처리됩니다. 캐시를 끄면 같은 문장의 반복 요청도 각각 과금될 수 있습니다. 클라이언트 연결 해제는 다음 쓰기에서 감지될 수 있으며 이미 전송한 요청의 과금 취소를 보장하지 않습니다.

<a id="request"></a>
## 합성 요청 · `POST /api/tts`

통합 설정 → 로컬 API에서 WAV 반환과 재생을 각각 **키 없이 허용**(기본), **로컬 전용 키 필요**, **차단**으로 지정합니다. 키는 Windows 사용자별로 발급합니다. 교체·폐기는 즉시 적용됩니다. 이미 재생 대기열에 등록된 음성은 취소되지 않습니다.

~~~http
POST /api/tts HTTP/1.1
Host: 127.0.0.1:18765
Authorization: Bearer <로컬 전용 키>
Content-Type: application/json

{"engine":"local","action":"audio","text":"시험 방송입니다."}
~~~

로컬 전용 키와 클라우드 호출용 DK 접근 키는 서로 바꿔 쓸 수 없습니다. 로컬 대체 합성은 루프백 수신에서 해당 로컬 동작을 키 없이 허용했을 때만 요청할 수 있습니다. 그 외에는 외부 전송 전에 `403`을 반환합니다.

### 헤더

| 이름 | 필수 | 값 |
| --- | :---: | --- |
| `Host` | 예 | `127.0.0.1:18765` · URL과 같은 포트. 일반 HTTP 클라이언트가 자동 설정 |
| `Content-Type` | 예 | `application/json` · 본문 인코딩은 UTF-8 |
| `Authorization` | 조건부 | 로컬 보호 동작은 `Bearer <로컬 전용 키>`, 클라우드는 `Bearer <DK 접근 키>` |
| `Origin` | 아니요 | 헤더가 있으면 수신 URL의 스킴·IP·포트와 일치해야 함 |

포트를 변경하면 URL과 헤더에도 같은 포트를 사용하세요. `localhost` 별칭이나 다른 출처의 웹 페이지에서 직접 호출하는 방식은 지원하지 않습니다.

### JSON 본문

| 필드 | 형식 | 필수 | 기본값 | 허용값 |
| --- | --- | :---: | --- | --- |
| `text` | string | 예 | — | 정규화 후 1~100자, 문자 또는 숫자 1개 이상 |
| `fallback` | string | 아니요 | `"none"` | `"local"`은 일반 서버에서 ElevenLabs 요청에만 허용 |
| `engine` | string | 아니요 | `"local"` | `"local"`, `"windows"`, `"ppaso"`, `"supertonic"`, `"elevenlabs"`, `"openai"` |
| `model` | string | 아니요 | 엔진별 기본값 | 로컬 모델 또는 공급자 모델 ID |
| `voice` | string 또는 로컬 정수 | 아니요 | 아래 참조 | 화자 ID |
| `action` | string | 아니요 | `"audio"` | `"audio"`, `"play"` |
| `speed` | number 또는 null | 아니요 | [서버 기본 속도](#speed) | 엔진별 범위 내 숫자 또는 `null` |

- 필드 이름과 `action`, `engine`, `fallback` 값은 대소문자를 구분합니다. 중복 필드와 미등록 필드는 `400`을 반환합니다.
- `text`는 줄바꿈을 LF로 통일하고 앞뒤 공백을 제거한 뒤 UTF-16 코드 단위로 셉니다. 내부 제어 문자는 LF만 허용합니다. 발음 사전 적용 후에도 100자 이내여야 합니다.
- `speaker`, `device`, `volume`는 트레이에서 설정합니다. JSON에 포함하면 `400`을 반환합니다.

<a id="selection"></a>
### 요청별 엔진과 음성

`POST /api/tts`의 WAV 반환과 재생에 적용합니다. `POST /api/tts/stream`은 클라우드 조합만 받습니다. 요청은 서버 기본값을 변경하지 않습니다.

- **로컬** — `engine` 생략 또는 `local`은 서버 기본 엔진을 사용합니다. `model`에 `ppaso` 또는 `supertonic`을 지정하면 해당 모델을 선택합니다. 엔진을 직접 지정하면 모델은 생략하거나 같은 ID를 사용하세요. Windows는 모델을 생략합니다.
- **화자** — 로컬은 0부터 시작하는 정수 또는 앞에 0을 붙이지 않은 십진 문자열입니다. Ppaso는 0, Supertonic은 0~9, Windows는 목록의 ID를 사용합니다. 생략하면 서버 기본 엔진에서는 기본 화자, 다른 엔진에서는 0입니다.
- **클라우드** — 공급자를 명시하세요. 생략한 ID는 해당 공급자의 기본값으로 채웁니다. 두 ID의 조합이 기본값이거나 **호출 음성** 탭에 등록돼 있어야 합니다. 동작별 권한과 인증도 필요합니다.
- 잘못된 형식, 명시적 null, 로컬 모델 불일치와 화자 범위 오류는 `400`, 허용되지 않은 클라우드 조합은 `403`, 로컬 모델 미설치는 `503`입니다.

~~~json
{"engine":"supertonic","voice":3,"text":"시험 방송입니다."}
~~~

다음 요청은 해당 조합을 먼저 허용해야 하며 외부 전송과 과금이 발생할 수 있습니다.

~~~json
{"engine":"openai","model":"gpt-realtime-2.1-mini","voice":"cedar","text":"시험 방송입니다."}
~~~

### OpenAI Realtime

**통합 설정 → 서비스 연결**에서 OpenAI 키를 저장하세요. **서버** 탭에서 발급한 DK 접근 키는 ElevenLabs와 공유합니다. **OpenAI** 탭에서 모델·화자와 동작별 권한을 따로 설정한 뒤 저장하세요. 새 권한은 기본 차단입니다.

~~~http
POST /api/tts HTTP/1.1
Host: 127.0.0.1:18765
Authorization: Bearer <DK 접근 키>
Content-Type: application/json

{"engine":"openai","action":"audio","text":"시험 방송입니다.","speed":1.05}
~~~

| 요청 | 필요한 OpenAI 권한 | 성공 응답 |
| --- | --- | --- |
| `POST /api/tts`, `audio` | WAV 반환 | 200 WAV |
| `POST /api/tts`, `play` | 스피커 재생 | 202 재생 대기열 등록 |
| `POST /api/tts/stream`, `audio` | 실시간 PCM 전송 | 200 PCM16 모노 24 kHz |

- `engine`에 `"openai"`를 명시합니다. 기본 모델은 `gpt-realtime-2.1-mini`, 기본 화자는 `marin`입니다. 생략한 항목은 저장 설정을 사용합니다. `fallback`은 생략 또는 `"none"`만 허용합니다.
- 전체 문장을 [Realtime WebSocket](https://developers.openai.com/api/docs/guides/voice-websockets?voice-api=realtime)에 전달합니다. 오디오 조각을 순서대로 수신하며 완료가 확인된 문장만 캐시합니다. 전송 중 오류가 나면 연결을 끊고 미완성 결과를 폐기합니다.
- 일·월간 전송 글자 수는 ElevenLabs와 분리합니다. 한도를 넘으면 연결 전에 429를 반환합니다. 전송 시도 글자 수와 [실제 토큰 요금](https://developers.openai.com/api/docs/models/gpt-realtime-2.1-mini/)은 다릅니다. 자동 재시도는 없습니다.
- 통합 설정 → 사용량에서 이 PC의 월간 입력·출력 토큰을 확인합니다. 완료된 합성의 [response.usage](https://developers.openai.com/api/docs/guides/realtime-costs)에 한정하며 캐시 재사용은 제외합니다. 토큰 집계 실패 시에도 완료된 음성은 반환합니다. 글자 수 한도를 확인할 수 없으면 새 전송은 503으로 차단합니다.
- 생성 모델의 원문 보존을 보장하지 않습니다. 숫자·장소·부정 표현을 포함한 방송은 사람이 먼저 확인하고 청취자에게 AI 합성 음성임을 알리세요.

### ElevenLabs

통합 설정 → 서비스 연결에서 API 키를 저장하고 모델과 화자를 선택합니다. 서버 탭에서 DK 접근 키를 발급하고 WAV 반환, 스피커 재생, 실시간 PCM 전송 권한을 각각 선택합니다. 확인 후 메인 창에서 저장 및 적용을 누르세요. 로컬 음성이 없으면 서버 탭에서 **클라우드 전용 서버**를 선택하세요. 이 선택만으로 호출 권한이 생기지는 않습니다.

~~~http
POST /api/tts HTTP/1.1
Host: 127.0.0.1:18765
Authorization: Bearer <DK 접근 키>
Content-Type: application/json

{"engine":"elevenlabs","action":"audio","text":"안내 말씀드립니다.","speed":1.05}
~~~

- DK 접근 키는 발급 창에서 한 번 표시됩니다. 교체와 폐기는 즉시 반영됩니다. 공급자 API 키는 서버 PC에만 저장하고 호출 앱에는 DK 접근 키만 제공하세요.
- 기본 권한은 모두 꺼져 있습니다. 허용한 요청은 추가 대화상자 없이 발음 사전을 적용한 문장을 외부로 전송해 과금될 수 있습니다. `engine`을 생략하면 로컬 엔진만 사용합니다. 클라우드 전용 서버는 `engine` 생략, `"local"` 엔진, 로컬 대체 요청에 `403`을 반환합니다.
- 일반 서버에서 `{"engine":"elevenlabs","action":"audio","text":"시험 방송입니다.","fallback":"local"}`처럼 명시하면 공급자 5xx, 시간 초과, DNS·연결 장애나 HTTP 요청 단계에서 감지한 응답 조기 종료 시 로컬 합성을 한 번 시도합니다. 서버의 로컬 화자와 속도를 사용하며 성공 시 `X-DK-TTS-Fallback` 응답 헤더에 사용한 엔진을 표시합니다. `play`에도 적용됩니다.
- 인증·권한·한도 오류에는 대체하지 않습니다. 유료 재시도는 없으며 이미 전송된 요청은 과금될 수 있습니다.
- WAV는 24 kHz 모노 PCM16 전체를 수신한 뒤 반환합니다. `play`도 완성된 음성이 대기열에 등록된 뒤 응답합니다. 스트리밍 재생은 트레이의 시험 합성에서만 지원합니다.
- 일반 캐시와 ElevenLabs 디스크 캐시가 모두 켜져야 전체 문장 WAV를 저장합니다. 같은 설정의 동시 WAV `audio` 요청은 진행 중인 한 건의 결과를 공유합니다. `play`는 각각 별도 요청입니다. 권한을 끄거나 키를 교체해도 기존 파일은 남으므로 필요하면 관리 캐시를 비우세요.
- `play`는 합성 전에 재생 대기열 자리를 예약합니다. 대기 및 예약 합계가 32건이면 503을 반환합니다. 재생 중인 1건은 별도입니다. 서버만 중지하면 등록된 방송이 유지됩니다. 프로그램 종료와 엔진 재시작은 재생 중인 방송과 대기열을 취소합니다.
- 클라우드 동시 요청은 최대 6건입니다. 대기열에서 60초가 지난 요청은 처리 차례에 거부합니다. 공급자 응답 제한 60초는 별도입니다. 호출 앱이 연결을 끊거나 권한을 철회해도 이미 전송한 요청에는 비용이 발생할 수 있습니다. 이미 등록된 재생은 재생 중지와 대기열 비우기로 제어하세요.

<a id="speed"></a>
### `speed` 범위와 우선순위

| 엔진 | 최솟값 | 최댓값 |
| --- | ---: | ---: |
| Windows | 0.5 | 2.0 |
| Ppaso | 0.8 | 1.2 |
| Supertonic 3 | 0.5 | 2.0 |
| ElevenLabs·OpenAI (소수점 둘째 자리까지) | 0.70 | 1.20 |

양 끝값을 포함합니다. 지정한 숫자는 해당 요청에만 적용됩니다. 생략하거나 `null`이면 클라우드는 해당 서비스에 저장한 속도를 사용합니다. 로컬은 요청 엔진과 저장된 엔진이 같을 때 저장된 속도, 다를 때 `1.0`을 사용합니다.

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
| `401 Unauthorized` | 로컬 전용 키 또는 DK 접근 키 누락·불일치·교체 | Bearer 헤더 확인 |
| `403 Forbidden` | IP 차단, 로컬 주소·출처 불일치, 전용 모드에서 로컬 요청, 동작 미허용 또는 서비스 설정 변경 | 주소와 포트, 로컬 API·서버 탭 권한 확인 |
| `404 Not Found` | 경로 불일치 | 경로와 마지막 슬래시, 쿼리 문자열 확인 |
| `405 Method Not Allowed` | 지원하지 않는 메서드 | 응답 헤더 `Allow` 확인 · 합성은 POST, 조회는 GET |
| `408 Request Timeout` | 요청 본문 수신 시간 초과 등 | 전송 지연 확인 |
| `413 Content Too Large` | 본문 8,192바이트 초과 | UTF-8 인코딩 후 크기 확인 |
| `415 Unsupported Media Type` | 잘못된 `Content-Type` | `application/json` 지정 |
| `429 Too Many Requests` | 서버 분당 요청 한도, 일·월 전송 한도 또는 공급자 요청 제한 | `Retry-After`가 있으면 지정된 초만큼 대기. 없으면 전송량과 구독 확인 |
| `500 Internal Server Error` | 합성 처리 실패 | 트레이 진단 확인 |
| `502 Bad Gateway` | 공급자 인증·합성·음성 형식 오류 | 서비스 연결과 모델 확인 |
| `503 Service Unavailable` | 서버 키 미발급·폐기, 설정 손상, 전송량 기록 오류·PC 날짜 역행, 시험 재생 중 스피커 요청, 대기열·동시 요청 한도, 엔진·장치·서비스 키 미준비 | 대기열, 모델, 저장한 키와 출력 장치 확인 |
| `504 Gateway Timeout` | 공급자 응답 시간 초과 | 사용량과 네트워크 상태 확인 |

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

### HTTPS 수신

| 설정 | 기본 URL 예시 | 호출 조건 |
| --- | --- | --- |
| HTTP 기본값 | `http://127.0.0.1:18765` | 루프백만 허용 |
| HTTPS 루프백 | `https://127.0.0.1:18765` | 로컬 동작별 인증 설정 적용 |
| HTTPS 사설 IPv4 | `https://192.168.1.20:18765` | IP 허용 및 동작별 키 필수 |
| HTTPS 사설 IPv6 | `https://[fd00::20]:18765` | IP 허용 및 동작별 키 필수 |

위 URL에 각 API 경로를 붙입니다. 기본 HTTP와 HTTPS는 동시에 열리지 않습니다. 사설 IP 수신에서는 로컬 음성의 키 없이 허용도 로컬 전용 키를 요구합니다. 로컬 대체는 사용할 수 없습니다. 상태 조회는 별도로 허용해야 합니다. 클라우드는 기존 DK 접근 키와 서비스 권한을 사용합니다.

[HTTPS 설정 안내](USAGE.md)를 따라 인증서와 주소를 설정하세요. 바인딩 점검은 클라이언트의 인증서 신뢰 여부를 확인하지 않습니다.

### 명령줄

설치 폴더에서 실행합니다. 아래 기능에는 별도의 HTTP 엔드포인트가 없습니다.

| PowerShell 명령 | 동작 |
| --- | --- |
| `.\DK-TTS-Engine.exe --mode http --port 18765` | 저장된 서버 모드로 시작 |
| `.\DK-TTS-Engine.exe --mode http --engine cloud-only` | 로컬 음성 없이 서버 시작 |
| `.\DK-TTS-Engine.exe --mode status` | 상주 엔진 상태를 JSON으로 출력 |
| `.\DK-TTS-Engine.exe --mode play-stop` | 현재 재생만 중지 |
| `.\DK-TTS-Engine.exe --mode queue-clear` | 재생 대기 중인 항목만 제거 |
| `.\DK-TTS-Engine.exe --mode http-stop` | HTTP 서버 중지 |
| `.\DK-TTS-Engine.exe --mode stop` | 상주 엔진 종료 |

### `status` 주요 필드

| 필드 | 의미 |
| --- | --- |
| `httpSecure` | 실행 중인 수신기가 HTTPS이면 true |
| `httpPort` | 수신 포트 · `null`이면 HTTP 서버 중지 상태 |
| `httpCloudOnly` | 클라우드 전용이면 true. 이때 httpEngine은 cloud-only, httpSpeaker는 null |
| `lastIssue`, `recentIssues` | 상주 엔진의 최근 진단 1건과 최신순 최대 8건. 기록이 없으면 각각 null과 빈 배열 |
| `recentIssues[].at`, `kind`, `provider` | UTC 시각, 오류 분류, 공급자(`openai`, `elevenlabs` 또는 null). 요청 본문과 인증 정보는 제외 |
| `httpStatus`, `partial`, `fallback` (각 진단 항목) | 처리 오류 코드 또는 null, PCM 응답 개시 후 중단 여부, 로컬 대체 처리 여부. 중단 시 오류 코드는 내부 분류로만 사용하며 이미 전송한 HTTP 200을 바꾸지 않음 |
| `cloudFallbacks` | 현재 서버에서 로컬 대체에 성공한 횟수 |
| `httpEngine`, `httpSpeaker` | HTTP 기본 엔진과 화자 ID |
| `ipAllowed`, `ipDenied` | 서버 시작 이후 IP 검사 통과·차단 횟수. 합성 성공 횟수와 별개 |
| `ipHistory` | 가장 최근 IP 판정 최대 8건. time은 Unix 초, allowed는 boolean |
| `httpLimited` | 서버 자체 분당 요청 한도로 거절한 횟수 |
| `httpWaiting`, `queued` | 각각 HTTP 합성 대기 수와 재생 대기 수 |
| `calls`, `hits` | 로컬 합성 횟수와 캐시 적중 횟수 |
| `pcmCompleted`, `pcmInterrupted` | 스트림 응답 완료 및 전송 시작 후 중단 횟수. 클라이언트 재생 완료와 별개 |
| `pcmFirstMs` | 최근 PCM 요청의 큐 등록부터 서버가 첫 데이터를 쓴 시점까지의 시간(ms) |
| `openAiCalls` | 현재 서버의 OpenAI 합성 성공 횟수. cloudCalls에 포함됨 |
| `cloudCalls`, `cloudHits`, `cloudJoined` | 현재 서버의 외부 합성 성공, 캐시 적중, 추가 동시 요청 병합 횟수 |
| `playFailures` | 재생 실패 횟수 |

### IP 정책과 요청 한도

**통합 설정 → IP 관리**에서 편집한 뒤 메인 창에서 **저장 및 적용**을 선택합니다. 전달 헤더는 IP 판정에 사용하지 않습니다. 등록되지 않은 외부 주소는 정책 시험에서도 차단됩니다. IP 규칙은 DK 접근 키나 서비스 권한을 부여하지 않습니다.

- 경로·메서드·형식·선언된 크기와 IP 검사를 통과한 요청은 본문 수신 전에 한도에 반영됩니다. 잘못된 본문, 인증 실패, 캐시 적중도 포함됩니다. 로컬과 클라우드가 한도를 공유합니다. 서버를 다시 시작하면 기록이 초기화됩니다.
- 서버 한도 초과 시 `429`와 `Retry-After`(초)를 반환합니다. 요청을 자동 재전송하지 않습니다.
- 대기 중인 요청은 실행 전에 IP 정책을 다시 확인합니다. 이미 공급자에게 전송한 요청의 과금과 등록된 재생은 취소되지 않습니다.

### 실행 규칙

- **설정 변경** — 서버 실행 중 메인 창에서 변경한 로컬 음성 설정은 자동 적용됩니다. 클라우드 설정과 권한은 저장 후 적용됩니다. 적용 이후 접수된 요청부터 새 설정을 사용하며, 대기 중인 요청은 접수 당시 설정을 사용하되 전용 모드로 바뀌면 대기 중인 로컬 요청도 차단합니다.
- **재생 순서** — 시험 재생과 상주 재생은 동시에 사용할 수 없습니다. 시험 재생 중에도 WAV 반환은 가능합니다. 대기열 등록 순서대로 재생합니다. 재생 중인 항목 외에 최대 32건까지 대기할 수 있습니다.
- **캐시** — 같은 합성 조건의 전체 문장 WAV를 재사용합니다. 캐시에 적중한 `audio` 응답은 앞선 합성 요청보다 먼저 도착할 수 있습니다. 같은 `play` 요청을 반복하면 매번 재생 대기열에 등록됩니다.

실제 방송 전에 출력 내용을 검토하고 합성 음성임을 알리세요. 모델별 사용 조건을 준수하고 소방·방재 현장에서 단독 경보 수단으로 사용하지 마세요.
