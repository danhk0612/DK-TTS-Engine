type AudioRequest = { text: string; action: "audio"; speed?: number };

function fail(message: string): never {
  console.error(message);
  process.exit(1);
}

const port = process.argv[2] ?? "18765";
if (!/^[0-9]{4,5}$/.test(port) || Number(port) < 1024 || Number(port) > 65535) {
  fail("포트는 1024~65535 사이의 숫자로 지정하세요.");
}

async function synthesize(request: AudioRequest): Promise<ArrayBuffer> {
  const response = await fetch(`http://127.0.0.1:${port}/api/tts`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(request),
    redirect: "error",
    signal: AbortSignal.timeout(120000),
  });
  if (response.status !== 200) {
    const hints = new Map([
      [400, "입력 문장과 길이(최대 100자)를 확인하세요."],
      [408, "요청 시간이 초과됐습니다. 엔진 상태를 확인하세요."],
      [413, "요청 크기를 줄이세요."],
      [503, "트레이 진단에서 엔진과 대기열 상태를 확인하세요."],
    ]);
    fail(`HTTP ${response.status} · ${hints.get(response.status) ?? "트레이 진단에서 엔진 상태와 포트를 확인하세요."}`);
  }
  if (response.headers.get("content-type") !== "audio/wav") fail("WAV 응답 형식 오류");
  const wav = await response.arrayBuffer();
  const header = new DataView(wav);
  if (wav.byteLength <= 44 || header.getUint32(0) !== 0x52494646 || // RIFF
      header.getUint32(8) !== 0x57415645 || // WAVE
      header.getUint32(4, true) !== wav.byteLength - 8) {
    fail("WAV 응답 오류");
  }
  return wav;
}

try {
  const audio = await synthesize({ text: "안내 말씀드립니다.", action: "audio" });
  console.log(`WAV ${audio.byteLength} bytes`);
} catch {
  fail(`로컬 요청 실패. 트레이에서 웹 서버 실행 상태와 포트 ${port} 설정을 확인하세요.`);
}
