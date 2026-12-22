<?php
// PHP CLI, allow_url_fopen=On
function failRequest(string $message): void {
    fwrite(STDERR, $message . PHP_EOL);
    exit(1);
}

$port = $argv[1] ?? '18765';
if (!preg_match('/^[0-9]{4,5}$/D', $port) || (int)$port < 1024 || (int)$port > 65535) {
    failRequest('포트는 1024~65535 사이의 숫자로 지정하세요.');
}
$body = json_encode(['text' => '안내 말씀드립니다.', 'action' => 'audio'], JSON_THROW_ON_ERROR);
$options = stream_context_create(['http' => [
    'method' => 'POST',
    'header' => "Content-Type: application/json; charset=utf-8\r\n",
    'content' => $body,
    'follow_location' => 0,
    'ignore_errors' => true,
    'timeout' => 120,
]]);
// Handle stream warnings here so that paths and response details stay private.
set_error_handler(static function () { return true; }, E_WARNING);
try {
    $wav = file_get_contents("http://127.0.0.1:$port/api/tts", false, $options);
    $headers = function_exists('http_get_last_response_headers')
        ? http_get_last_response_headers() : ($http_response_header ?? []);
} finally {
    restore_error_handler();
}
if ($wav === false || !preg_match('~^HTTP/\S+\s+(\d{3})\b~', $headers[0] ?? '', $match)) {
    failRequest("로컬 요청 실패. 트레이에서 웹 서버 실행 상태와 포트 $port 설정을 확인하세요.");
}
$status = (int)$match[1];
if ($status !== 200) {
    $hints = [
        400 => '입력 문장과 길이(최대 100자)를 확인하세요.',
        408 => '요청 시간이 초과됐습니다. 엔진 상태를 확인하세요.',
        413 => '요청 크기를 줄이세요.',
        503 => '트레이 진단에서 엔진과 대기열 상태를 확인하세요.',
    ];
    failRequest("HTTP $status · " . ($hints[$status] ?? '트레이 진단에서 엔진 상태와 포트를 확인하세요.'));
}
if (!preg_grep('~^Content-Type:\s*audio/wav\s*$~i', $headers) || strlen($wav) <= 44 || substr($wav, 0, 4) !== 'RIFF'
    || substr($wav, 8, 4) !== 'WAVE' || unpack('V', substr($wav, 4, 4))[1] !== strlen($wav) - 8) {
    failRequest('WAV 응답 오류');
}
echo 'WAV ', strlen($wav), " bytes\n";
