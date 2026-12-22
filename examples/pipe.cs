#:property PublishAot=false
#:property TargetFramework=net10.0-windows
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

// 같은 Windows 사용자와 세션에서 Ppaso 상주 엔진을 먼저 시작한다.
using var user = WindowsIdentity.GetCurrent();
using var process = Process.GetCurrentProcess();
var name = $"DK-TTS-Engine-v2-{user.User!.Value}-{process.SessionId}";
using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
await pipe.ConnectAsync(5000);
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var token = deadline.Token;
var body = JsonSerializer.SerializeToUtf8Bytes(new {
    Mode = "render",
    Settings = new { Name = "ppaso", Threads = 2, Speaker = 0 },
    Input = new { Text = "안내 말씀드립니다.", Speed = 1, Speaker = 0 },
    Play = false
});
await pipe.WriteAsync(BitConverter.GetBytes(body.Length), token);
await pipe.WriteAsync(body, token);

var prefix = new byte[4];
await pipe.ReadExactlyAsync(prefix, token);
int length = BitConverter.ToInt32(prefix);
if (length is <= 0 or > 16384) throw new InvalidDataException("응답 크기 오류");
var payload = new byte[length];
await pipe.ReadExactlyAsync(payload, token);
using var reply = JsonDocument.Parse(payload);
if (reply.RootElement.GetProperty("Error").GetString() is string error) throw new IOException(error);
string? path = reply.RootElement.GetProperty("Value").GetString();
if (!File.Exists(path)) throw new IOException("출력 WAV가 없습니다.");
Console.WriteLine(path);
