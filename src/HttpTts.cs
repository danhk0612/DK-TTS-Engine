using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using System.Text.Json;
using System.Text.Json.Serialization;

// Bound concurrent HTTP traffic separately from the single synthesis queue.
sealed class HttpTts : IDisposable
{
    const int MaxBody = 8192;
    readonly string root;
    readonly HttpListener listener = new();
    readonly CancellationTokenSource stop = new();
    const int MaxActive=8;
    const int MaxPending=MaxActive+8;
    int reading;
    internal int Reading => Volatile.Read(ref reading);
    sealed record Job(Settings Model,Request Input,bool Play,Preferences Options,long Ready,TaskCompletionSource<byte[]?> Done);
    readonly Channel<Job> jobs=Channel.CreateBounded<Job>(new BoundedChannelOptions(MaxPending) { SingleReader=true });
    Task? loop, consumer;
    long queueTicks;
    public double QueueMs => Interlocked.Read(ref queueTicks)*1000d/Stopwatch.Frequency;
    public int Waiting => jobs.Reader.Count;
    readonly Func<Settings,Request,CancellationToken,Preferences,byte[]?>? lookup;
    readonly Func<Settings, Request, bool, CancellationToken, Preferences, byte[]?> render;
    long writeTicks;
    public double WriteMs => Interlocked.Read(ref writeTicks)*1000d/Stopwatch.Frequency;
    public int Port { get; }
    volatile Settings defaults;
    public Settings Settings => defaults;
    internal void Update(Settings settings) => defaults=settings;
    internal Action<int,string>? OnError { get; init; }

    sealed record Body(string text, float? speed = null, string action = "audio");
    static readonly JsonSerializerOptions Json = new() {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public HttpTts(int port, Settings settings, string root, Func<Settings,Request,bool,CancellationToken,Preferences,byte[]?> render,
        Func<Settings,Request,CancellationToken,Preferences,byte[]?>? lookup=null)
    {
        this.root = root;
        Port = port;
        defaults = settings;
        this.render = render;
        this.lookup = lookup;
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try { listener.Start(); }
        catch (HttpListenerException ex)
        {
            listener.Close();
            stop.Dispose();
            throw new IOException($"HTTP 시작 실패. 포트 {port} 사용 여부와 수신 권한을 확인하세요. ({ex.ErrorCode})");
        }
    }

    public void Begin()
    {
        consumer=Task.Run(Drain);
        loop=Task.Run(Listen);
    }

    async Task Listen()
    {
        var pending=new List<Task>(MaxPending);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                for (int i=pending.Count-1;i>=0;i--)
                {
                    if (!pending[i].IsCompleted) continue;
                    await pending[i];
                    pending.RemoveAt(i);
                }
                if (stop.IsCancellationRequested) break;
                // Allow up to eight extra contexts only while bodies are incomplete.
                if (pending.Count>=Math.Min(MaxPending,MaxActive+Reading))
                {
                    await Task.WhenAny(pending);
                    continue;
                }
                try { pending.Add(Handle(await listener.GetContextAsync())); }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    if (!listener.IsListening || stop.IsCancellationRequested) break;
                }
            }
        }
        finally
        {
            jobs.Writer.TryComplete();
            await Task.WhenAll(pending);
        }
    }

    async Task Handle(HttpListenerContext context)
    {
        try
        {
            using var response = context.Response;
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            var (status, data) = await Process(context.Request);
            if (status==405) response.Headers["Allow"] = "POST";
            response.StatusCode = status;
            response.ContentType = status==200 ? "audio/wav" : "application/json; charset=utf-8";
            response.ContentLength64 = data.Length;
            long start=Stopwatch.GetTimestamp();
            await response.OutputStream.WriteAsync(data,stop.Token).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10),stop.Token);
            Interlocked.Add(ref writeTicks,Stopwatch.GetTimestamp()-start);
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or IOException or
            OperationCanceledException or TimeoutException or InvalidOperationException)
        {
            // A disconnected caller must not stop later requests.
            // The response is disposed by the using declaration above.
        }
    }

    async Task Drain()
    {
        await foreach (var job in jobs.Reader.ReadAllAsync())
        {
            if (stop.IsCancellationRequested) { job.Done.TrySetCanceled(); continue; }
            Interlocked.Add(ref queueTicks,Stopwatch.GetTimestamp()-job.Ready);
            try { job.Done.TrySetResult(render(job.Model,job.Input,job.Play,stop.Token,job.Options)); }
            catch (Exception e) { job.Done.TrySetException(e); }
        }
    }

    (int, byte[]) Error(int code, string message,string reason="http")
    {
        // Never pass request data, exception text or the response body to diagnostics.
        OnError?.Invoke(code,reason);
        return (code,JsonSerializer.SerializeToUtf8Bytes(new { accepted=false, error=message }));
    }

    async Task<(int,byte[])> Process(HttpListenerRequest request)
    {
        if (!IPAddress.IsLoopback(request.RemoteEndPoint.Address) ||
            !IPAddress.IsLoopback(request.LocalEndPoint.Address) ||
            request.UserHostName != $"127.0.0.1:{Port}" ||
            (request.Headers["Origin"] is string origin && origin != $"http://127.0.0.1:{Port}"))
            return Error(403,"로컬 요청만 허용합니다.");
        if (request.RawUrl!="/api/tts") return Error(404,"경로 오류");
        if (request.HttpMethod!="POST") return Error(405,"POST만 지원합니다.");
        if (!string.Equals(request.ContentType?.Split(';')[0].Trim(),"application/json",StringComparison.OrdinalIgnoreCase))
            return Error(415,"application/json 형식이 필요합니다.");
        if (request.ContentLength64>MaxBody) return Error(413,"요청 크기 초과");

        try
        {
            byte[] buffer = new byte[MaxBody+1];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            int length = 0;
            Interlocked.Increment(ref reading);
            try
            {
                while (length<=MaxBody)
                {
                    int n = await request.InputStream.ReadAsync(buffer.AsMemory(length),deadline.Token)
                        .AsTask().WaitAsync(deadline.Token);
                    if (n==0) break;
                    length+=n;
                }
            }
            finally { Interlocked.Decrement(ref reading); }
            if (length>MaxBody) return Error(413,"요청 크기 초과");
            var body = JsonSerializer.Deserialize<Body>(buffer.AsSpan(0,length),Json);
            if (body?.text==null || body.action is not ("audio" or "play"))
                return Error(400,"text 또는 action 오류");
            // Preserve the accepted request's model across lookup and queued synthesis.
            var model = Settings;
            var prefs = Preferences.Load(root);
            float speed = body.speed ?? (prefs.Engine==model.Name ? prefs.Speed : 1);
            var input = new Request(body.text,speed,model.Speaker).Normalize();
            if (model.Name=="ppaso" && input.Speed is < 0.8f or > 1.2f) return Error(400,"Ppaso 속도는 0.80~1.20배입니다.","speed");
            if (body.action=="audio" && lookup?.Invoke(model,input,stop.Token,prefs) is { } hit) return (200,hit);
            var done=new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!jobs.Writer.TryWrite(new Job(model,input,body.action=="play",prefs,Stopwatch.GetTimestamp(),done)))
                return Error(503,"HTTP 요청을 접수할 수 없습니다.","busy");
            byte[]? wave = await done.Task;
            return wave==null ? (202,JsonSerializer.SerializeToUtf8Bytes(new { accepted=true })) : (200,wave);
        }
        catch (JsonException) { return Error(400,"JSON 형식 또는 필드 오류"); }
        catch (ArgumentException) { return Error(400,"입력 또는 옵션 오류"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Error(408,"요청 시간 초과"); }
        catch (Playback.QueueFullException e) { return Error(503,e.Message,"queue"); }
        catch (Playback.DeviceException) { return Error(503,"합성 또는 재생 장치를 사용할 수 없습니다.","device"); }
        catch (IOException) { return Error(503,"합성 또는 재생 장치를 사용할 수 없습니다."); }
        catch (Exception) { return Error(500,"합성 처리 실패"); }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Close();
        try { loop?.GetAwaiter().GetResult(); }
        finally
        {
            jobs.Writer.TryComplete();
            consumer?.GetAwaiter().GetResult();
            stop.Dispose();
        }
    }
}
