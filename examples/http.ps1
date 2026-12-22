#requires -Version 7.0
param(
    [ValidateRange(1024,65535)][int]$Port = 18765,
    [string]$Text = '안내 말씀드립니다.'
)
$ErrorActionPreference = 'Stop'
$body = @{ text = $Text; action = 'audio' } | ConvertTo-Json -Compress
try {
    $response = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/api/tts" -Method Post -NoProxy `
        -ContentType 'application/json; charset=utf-8' -Body $body -MaximumRedirection 0 -TimeoutSec 120 -SkipHttpErrorCheck
} catch {
    throw "로컬 요청 실패. 트레이에서 웹 서버 실행 상태와 포트 $Port 설정을 확인하세요."
}
if ($response.StatusCode -ne 200) {
    $hint = switch ([int]$response.StatusCode) {
        400 { '입력 문장과 길이(최대 100자)를 확인하세요.' }
        408 { '요청 시간이 초과됐습니다. 엔진 상태를 확인하세요.' }
        413 { '요청 크기를 줄이세요.' }
        503 { '트레이 진단에서 엔진과 대기열 상태를 확인한 뒤 다시 시도하세요.' }
        default { '트레이 진단에서 엔진 상태와 포트를 확인하세요.' }
    }
    throw "HTTP $([int]$response.StatusCode) · $hint"
}
$wav = $response.Content
if ($response.Headers['Content-Type'] -notcontains 'audio/wav' -or $wav -isnot [byte[]] -or $wav.Length -le 44 -or
    [Text.Encoding]::ASCII.GetString($wav,0,4) -ne 'RIFF' -or
    [Text.Encoding]::ASCII.GetString($wav,8,4) -ne 'WAVE' -or
    [BitConverter]::ToInt32($wav,4) -ne ($wav.Length - 8)) { throw 'WAV 응답 오류' }
"WAV $($wav.Length) bytes"
