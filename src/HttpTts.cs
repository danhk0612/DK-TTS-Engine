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
    internal ApiKeys Keys { get; init; }=new(_=>null);
    internal ElevenHttp? Cloud { get; init; }
    readonly record struct Output(byte[]? Wave,string? Fallback=null);
    sealed record Job(IPAddress Peer,long LocalStamp,ElevenHttp.Grant? Grant,Settings Model,Request Input,bool Play,Preferences Options,long Ready,TaskCompletionSource<Output> Done,HttpPcm? Stream);
    readonly Channel<Job> jobs=Channel.CreateBounded<Job>(new BoundedChannelOptions(MaxPending) { SingleReader=true });
    // A delayed audio download must not stall local synthesis. All play
    // requests stay in the original FIFO, including ElevenLabs.
    readonly Channel<Job> cloudAudio=Channel.CreateBounded<Job>(new BoundedChannelOptions(MaxPending) { SingleReader=true });
    readonly Dictionary<(ElevenHttp.Grant,Request,Preferences),TaskCompletionSource<Output>> flights=new();
    Task? loop, consumer, cloudConsumer;
    int joined,cloudPending,fallbacks;
    internal int Fallbacks => Volatile.Read(ref fallbacks);
    internal int Joined => Volatile.Read(ref joined);
    internal sealed class RequestWindow(Func<long> milliseconds)
    {
        readonly Queue<long> accepted=new();
        long limited;
        internal long Limited => Interlocked.Read(ref limited);

        internal int RetrySeconds(int max)
        {
            lock (accepted)
            {
                if (max==0) { accepted.Clear(); return 0; }
                long now=milliseconds();
                while (accepted.TryPeek(out long time) && now-time>=60000) accepted.Dequeue();
                if (accepted.Count<max) { accepted.Enqueue(now); return 0; }
                Interlocked.Increment(ref limited);
                // When the limit was reduced, enough old requests must expire first.
                long delay=60000-(now-accepted.ElementAt(accepted.Count-max));
                return (int)((delay+999)/1000);
            }
        }
    }
    internal readonly RequestWindow Rate=new(()=>Environment.TickCount64);
    long ipAllowed,ipDenied;
    readonly Queue<(long Time,bool Allowed)> history=new();
    internal long IpAllowed => Interlocked.Read(ref ipAllowed);
    internal long IpDenied => Interlocked.Read(ref ipDenied);
    internal object[] IpHistory
    {
        get { lock (history) return history.Reverse().Select(x=>(object)new { time=x.Time,allowed=x.Allowed }).ToArray(); }
    }

    bool CheckIp(IPAddress peer,string rules)
    {
        bool allow=IpPolicy.Parse(rules).Allows(peer);
        if (allow) Interlocked.Increment(ref ipAllowed);
        else Interlocked.Increment(ref ipDenied);
        lock (history)
        {
            if (history.Count==8) history.Dequeue();
            history.Enqueue((DateTimeOffset.UtcNow.ToUnixTimeSeconds(),allow));
        }
        return allow;
    }

    long queueTicks;
    public double QueueMs => Interlocked.Read(ref queueTicks)*1000d/Stopwatch.Frequency;
    public int Waiting => jobs.Reader.Count+cloudAudio.Reader.Count;
    readonly Func<Settings,Request,CancellationToken,Preferences,byte[]?>? lookup;
    readonly Func<Settings, Request, bool, CancellationToken, Preferences, Action, byte[]?> render;
    long writeTicks,pcmCompleted,pcmInterrupted,pcmFirstMs;
    internal long PcmCompleted => Interlocked.Read(ref pcmCompleted);
    internal long PcmInterrupted => Interlocked.Read(ref pcmInterrupted);
    internal long PcmFirstMs => Interlocked.Read(ref pcmFirstMs);
    public double WriteMs => Interlocked.Read(ref writeTicks)*1000d/Stopwatch.Frequency;
    public int Port { get; }
    internal HttpsOptions Endpoint { get; }
    volatile Settings defaults;
    public Settings Settings => defaults;
    internal void Update(Settings settings) => defaults=settings;
    internal Action<int,string,string?,bool>? OnError { get; init; }
    internal Action<string>? OnFallback { get; init; }

    sealed record Body(string text, float? speed = null, string action = "audio", string engine = "local",string fallback = "none",
        JsonElement model=default,JsonElement voice=default);

    static string? Id(JsonElement field,bool number=false)
    {
        if (field.ValueKind==JsonValueKind.Undefined) return null;
        string? id=field.ValueKind==JsonValueKind.String ? field.GetString() :
            number && field.ValueKind==JsonValueKind.Number ? field.GetRawText() : null;
        if (id is not { Length:>0 and <=128 } || id.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new ArgumentException("model 또는 voice 형식 오류");
        return id;
    }

    internal Func<string,bool> Installed { get; init; } = name=>Preferences.Engines.Contains(name) && Preferences.Available(name);
    internal Func<string[]> WindowsVoices { get; init; } = HttpCatalog.WindowsVoices;

    async Task<Settings> ResolveLocal(Body body,Settings current)
    {
        string? model=Id(body.model),voice=Id(body.voice,true);
        string name=body.engine=="local" ? model ?? current.Name : body.engine;
        var spec=EngineSpec.For(name);
        if (model!=null && (!spec.RequiresModel || name!=model))
            throw new ArgumentException("선택한 엔진과 모델이 다릅니다.");
        int speaker=name==current.Name ? current.Speaker : 0;
        if (voice!=null && (!int.TryParse(voice,System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,out speaker) || (voice.Length>1 && voice[0]=='0')))
            throw new ArgumentException("화자 번호 오류");
        if (spec.VoiceCount is int limit && speaker>=limit) throw new ArgumentException("화자 범위 오류");
        if (name==current.Name && speaker==current.Speaker) return current;
        if (!Installed(name)) throw new CloudFailure(503,"현재 설치에서 선택한 모델을 사용할 수 없습니다.","model");
        if (name=="windows")
        {
            string[] voices;
            try { voices=await Task.Run(WindowsVoices,stop.Token); }
            catch (Exception e) when (e is not OperationCanceledException)
            { throw new CloudFailure(503,"Windows 음성 목록을 확인할 수 없습니다.","model"); }
            if (speaker>=voices.Length) throw new ArgumentException("Windows 화자 범위 오류");
        }
        return new Settings(name,current.Threads,speaker);
    }
    static readonly JsonSerializerOptions Json = new() {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public HttpTts(int port, Settings settings, string root, Func<Settings,Request,bool,CancellationToken,Preferences,Action,byte[]?> render,
        Func<Settings,Request,CancellationToken,Preferences,byte[]?>? lookup=null,HttpsOptions? endpoint=null)
    {
        this.root = root;
        Port = port;
        defaults = settings;
        this.render = render;
        this.lookup = lookup;
        Endpoint=endpoint ?? new();
        try
        {
            Endpoint.Check(port);
            listener.Prefixes.Add(Endpoint.Url(port));
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            listener.Close();
            stop.Dispose();
            throw new IOException($"HTTP(S) 시작 실패. 포트 {port} 사용 여부와 URL 예약 권한을 확인하세요. ({ex.ErrorCode})");
        }
        catch
        {
            listener.Close();
            stop.Dispose();
            throw;
        }
    }

    public void Begin()
    {
        consumer=Task.Run(()=>Drain(jobs.Reader));
        cloudConsumer=Task.Run(()=>Drain(cloudAudio.Reader));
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
            cloudAudio.Writer.TryComplete();
            await Task.WhenAll(pending);
        }
    }

    static bool CatalogPath(string? path) => path is "/api/engines" or "/api/models" or "/api/voices";
    static bool ReadPath(string? path) => path is "/api/status" or "/api/health" || CatalogPath(path);

    async Task Handle(HttpListenerContext context)
    {
        try
        {
            using var response = context.Response;
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            (int status,byte[] data) reply;
            try { reply=await Process(context.Request,response); }
            catch
            {
                if (response.SendChunked) { Interlocked.Increment(ref pcmInterrupted); response.Abort(); }
                throw;
            }
            var (status,data)=reply;
            // After the first PCM block an error must interrupt the transfer, never append JSON.
            if (response.SendChunked)
            {
                if (status!=200) { Interlocked.Increment(ref pcmInterrupted); response.Abort(); }
                else Interlocked.Increment(ref pcmCompleted);
                return;
            }
            if (status==401) response.Headers["WWW-Authenticate"]="Bearer";
            bool statusPath=ReadPath(context.Request.RawUrl);
            if (status==405) response.Headers["Allow"] = statusPath?"GET":"POST";
            response.StatusCode = status;
            response.ContentType = status==200 && !statusPath ? "audio/wav" : "application/json; charset=utf-8";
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

    async Task Drain(ChannelReader<Job> reader)
    {
        await foreach (var job in reader.ReadAllAsync())
        {
            Interlocked.Add(ref queueTicks,Stopwatch.GetTimestamp()-job.Ready);
            try
            {
                if (stop.IsCancellationRequested) { job.Done.TrySetCanceled(); continue; }
                if (job.Grant==null) RecheckLocal(job.Peer,job.Play,job.LocalStamp);
                if (job.Grant!=null && Stopwatch.GetElapsedTime(job.Ready)>TimeSpan.FromSeconds(60))
                    throw new CloudFailure(503,"클라우드 요청 대기 시간이 초과되어 합성하지 않았습니다.","cloud-wait");
                job.Done.TrySetResult(RenderJob(job));
            }
            catch (Exception e) { job.Done.TrySetException(e); }
            finally
            {
                if (job.Grant!=null && !job.Play && job.Stream==null)
                {
                    var key=(job.Grant,job.Input,job.Options);
                    lock (flights)
                        if (flights.GetValueOrDefault(key)==job.Done) flights.Remove(key);
                }
            }
        }
    }

    void RequireLocal(Preferences options,bool play,bool fallback)
    {
        string mode=Endpoint.Mode(options.LocalMode(play));
        if (mode=="deny" || (fallback && mode!="open"))
            throw new CloudFailure(403,"로컬 작업 또는 로컬 대체가 허용되지 않습니다.","local-access");
    }

    void RecheckLocal(IPAddress peer,bool play,long stamp,ElevenHttp.Grant? fallback=null)
    {
        var latest=Preferences.HttpSettings(root,Endpoint);
        if (!IpPolicy.Parse(latest.IpRules).Allows(peer))
            throw new CloudFailure(403,"IP 접근 정책에 따라 차단됐습니다.","ip-denied");
        if (Settings.CloudOnly) throw new CloudFailure(403,"클라우드 전용 서버입니다.","cloud-only");
        RequireLocal(latest,play,fallback!=null);
        if (fallback!=null)
        {
            if (Settings!=fallback.Fallback) throw new CloudFailure(403,"로컬 설정이 변경됐습니다.","local-access");
            Cloud!.CheckFallback(fallback,play);
        }
        else if ((stamp==0 && Endpoint.Mode(latest.LocalMode(play))=="key") ||
            (stamp!=0 && Keys.Credential(CloudService.DkLocal).Stamp!=stamp))
            throw new CloudFailure(401,"로컬 접근 키가 변경됐습니다.","local-key");
    }

    Output RenderJob(Job job)
    {
        if (job.Grant is not { } grant)
            return new(render(job.Model,job.Input,job.Play,stop.Token,job.Options,
                ()=>RecheckLocal(job.Peer,job.Play,job.LocalStamp)));
        try { return new(Cloud!.Render(grant,job.Input,job.Play,job.Options,stop.Token,job.Stream)); }
        catch (CloudFailure e) when (e.Transient && grant.Fallback!=null)
        {
            stop.Token.ThrowIfCancellationRequested();
            // Do not switch voices or bypass cloud-only mode while a request is waiting.
            if (Settings!=grant.Fallback || Settings.CloudOnly) throw;
            RecheckLocal(job.Peer,job.Play,0,grant);
            float speed=job.Options.Engine==job.Model.Name ? job.Options.Speed : 1;
            var local=new Request(job.Input.Text,speed,job.Model.Speaker).Normalize();
            var wave=render(job.Model,local,job.Play,stop.Token,job.Options,()=>RecheckLocal(job.Peer,job.Play,0,grant));
            Interlocked.Increment(ref fallbacks);
            OnFallback?.Invoke(e.Kind);
            return new(wave,job.Model.Name);
        }
    }

    async Task<(int,byte[])> Process(HttpListenerRequest request,HttpListenerResponse response)
    {
        string? provider=null;
        (int,byte[]) Error(int code,string message,string reason="http")
        {
            // Only fixed diagnostic codes, never request data or exception text.
            if (!stop.IsCancellationRequested) OnError?.Invoke(code,reason,provider,response.SendChunked);
            return (code,JsonSerializer.SerializeToUtf8Bytes(new { accepted=false, error=message }));
        }
        if (!Endpoint.Accepts(Port,request.IsSecureConnection,request.LocalEndPoint.Address,
                request.RemoteEndPoint.Address,request.UserHostName,request.Headers["Origin"]))
            return Error(403,"수신 주소와 요청 출처를 확인하세요.");
        bool statusPath=ReadPath(request.RawUrl);
        bool streaming=request.RawUrl=="/api/tts/stream";
        if (!statusPath && !streaming && request.RawUrl!="/api/tts") return Error(404,"경로 오류");
        if (request.HttpMethod!=(statusPath?"GET":"POST")) return Error(405,statusPath?"GET만 지원합니다.":"POST만 지원합니다.");
        if (!statusPath && !string.Equals(request.ContentType?.Split(';')[0].Trim(),"application/json",StringComparison.OrdinalIgnoreCase))
            return Error(415,"application/json 형식이 필요합니다.");
        if (request.ContentLength64>MaxBody) return Error(413,"요청 크기 초과");

        bool cloudSlot=false;
        try
        {
            var peer=request.RemoteEndPoint.Address;
            var initial=Preferences.HttpSettings(root,Endpoint);
            if (!CheckIp(peer,initial.IpRules)) return Error(403,"IP 접근 정책에 따라 차단됐습니다.","ip-denied");
            int retry=Rate.RetrySeconds(initial.HttpPerMinute);
            if (retry>0)
            {
                response.Headers["Retry-After"]=retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Error(429,"서버의 분당 요청 한도를 초과했습니다.","http-rate");
            }
            if (statusPath)
            {
                bool catalog=CatalogPath(request.RawUrl);
                if (!(catalog ? initial.LocalCatalog : initial.LocalStatus))
                    return Error(403,"조회 권한이 없습니다.","local-access");
                long revision=Keys.Authenticate(request.Headers["Authorization"],CloudService.DkLocal);
                var current=Settings;
                if (catalog)
                {
                    var items=await Task.Run(()=>HttpCatalog.Read(request.RawUrl!,current,initial),stop.Token);
                    var latest=Preferences.HttpSettings(root,Endpoint);
                    if (!latest.LocalCatalog || !IpPolicy.Parse(latest.IpRules).Allows(peer) ||
                        current!=Settings || latest.Eleven!=initial.Eleven || latest.OpenAi!=initial.OpenAi)
                        return Error(403,"조회 설정이 변경됐습니다.","local-access");
                    if (Keys.Credential(CloudService.DkLocal).Stamp!=revision)
                        return Error(401,"로컬 전용 키가 변경됐습니다.","local-key");
                    return (200,items);
                }
                if (request.RawUrl=="/api/health")
                    return (200,JsonSerializer.SerializeToUtf8Bytes(new { status="ok" }));
                return (200,JsonSerializer.SerializeToUtf8Bytes(new {
                    version=ProductBuild.Version,cloudOnly=current.CloudOnly,engine=current.Name,waiting=Waiting
                }));
            }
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
            if (streaming && (body.engine is not ("elevenlabs" or "openai") || body.action!="audio" || body.fallback!="none"))
                return Error(400,"스트리밍은 클라우드 audio만 지원하며 대체 합성을 허용하지 않습니다.");
            if (body.fallback!="none" && !(body.fallback=="local" && body.engine=="elevenlabs"))
                return Error(400,"지원하지 않는 fallback입니다.");
            // Preserve the accepted request's model across lookup and queued synthesis.
            var model = Settings;
            var prefs = Preferences.HttpSettings(root,Endpoint);
            if (initial.IpRules!=prefs.IpRules && !CheckIp(peer,prefs.IpRules))
                return Error(403,"IP 접근 정책에 따라 차단됐습니다.","ip-denied");
            long localStamp=0;
            ElevenHttp.Grant? grant=null;
            Request input;
            if (body.engine is "elevenlabs" or "openai")
            {
                if (Cloud==null) return Error(403,"클라우드 호출이 허용되지 않습니다.");
                bool openAi=body.engine=="openai";
                provider=openAi ? "openai" : "elevenlabs";
                var selected=openAi ? prefs.OpenAi : prefs.Eleven;
                grant=Cloud.Authorize(request.Headers["Authorization"],body.action=="play",selected,peer,
                    openAi ? CloudService.OpenAI : CloudService.ElevenLabs,streaming,Id(body.model),Id(body.voice));
                if (body.fallback=="local")
                {
                    if (model.CloudOnly) return Error(403,"클라우드 전용 서버에서는 로컬 대체가 불가능합니다.","cloud-only");
                    RequireLocal(prefs,body.action=="play",true);
                    grant=grant with { Fallback=model };
                }
                float speed=body.speed ?? (float)selected.Speed;
                if (!(speed>=0.70f && speed<=1.20f) || (float)Math.Round(speed,2)!=speed)
                    return Error(400,"클라우드 속도는 0.70~1.20배이며 소수점 둘째 자리까지 지원합니다.","cloud");
                input=new Request(body.text,speed,0).Normalize();
                // Reserve capacity for local clients while the provider is slow.
                cloudSlot=true;
                if (Interlocked.Increment(ref cloudPending)>MaxActive-2)
                    return Error(503,"클라우드 동시 요청 한도 초과","busy");
            }
            else
            {
                if (body.engine==null || (body.engine!="local" && EngineSpec.Find(body.engine)==null)) return Error(400,"지원하지 않는 engine입니다.");
                if (model.CloudOnly) return Error(403,"클라우드 전용 서버에서는 engine을 elevenlabs 또는 openai로 지정하세요.","cloud-only");
                RequireLocal(prefs,body.action=="play",false);
                if (Endpoint.Mode(prefs.LocalMode(body.action=="play"))=="key")
                    localStamp=Keys.Authenticate(request.Headers["Authorization"],CloudService.DkLocal);
                model=await ResolveLocal(body,model);
                float speed=body.speed ?? (prefs.Engine==model.Name ? prefs.Speed : 1);
                input=new Request(body.text,speed,model.Speaker).Normalize();
                if (!EngineSpec.For(model.Name).AcceptsSpeed(input.Speed)) return Error(400,"Ppaso 속도는 0.80~1.20배입니다.","speed");
                if (body.action=="audio" && lookup?.Invoke(model,input,stop.Token,prefs) is { } hit)
                {
                    RecheckLocal(peer,false,localStamp);
                    return (200,hit);
                }
            }
            var done=new TaskCompletionSource<Output>(TaskCreationOptions.RunContinuationsAsynchronously);
            long ready=Stopwatch.GetTimestamp();
            var job=new Job(peer,localStamp,grant,model,input,body.action=="play",prefs,ready,done,
                streaming ? new HttpPcm(response,()=>Interlocked.Exchange(ref pcmFirstMs,
                    (long)Stopwatch.GetElapsedTime(ready).TotalMilliseconds)) : null);
            if (streaming)
            {
                if (!cloudAudio.Writer.TryWrite(job)) return Error(503,"스트리밍 대기열이 가득 찼습니다.","busy");
            }
            else if (grant!=null && !job.Play)
            {
                var key=(grant,input,prefs);
                lock (flights)
                {
                    if (flights.TryGetValue(key,out var active) && !active.Task.IsCompleted)
                    {
                        Interlocked.Increment(ref joined);
                        done=active;
                    }
                    else if (cloudAudio.Writer.TryWrite(job)) flights[key]=done;
                    else return Error(503,"HTTP 요청을 접수할 수 없습니다.","busy");
                }
            }
            else if (!jobs.Writer.TryWrite(job))
                return Error(503,"HTTP 요청을 접수할 수 없습니다.","busy");
            var (wave,fallback)=await done.Task;
            if (streaming) return (200,Array.Empty<byte>());
            if (wave!=null && (grant==null || fallback!=null)) RecheckLocal(peer,false,localStamp,grant);
            if (fallback!=null) response.Headers["X-DK-TTS-Fallback"]=fallback;
            return wave==null ? (202,JsonSerializer.SerializeToUtf8Bytes(new { accepted=true })) : (200,wave);
        }
        catch (CloudFailure e) { return Error(e.Status,e.Message,e.Kind); }
        catch (Preferences.HttpSettingsException) { return Error(503,"HTTP 설정을 확인하세요.","ip-settings"); }
        catch (JsonException) { return Error(400,"JSON 형식 또는 필드 오류"); }
        catch (ArgumentException) { return Error(400,"입력 또는 옵션 오류"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return Error(408,"요청 시간 초과"); }
        catch (Playback.QueueFullException e) { return Error(503,e.Message,"queue"); }
        catch (Playback.DeviceException e) when (e.InnerException is WaveDevice.BusyException)
        { return Error(503,"시험 재생 중입니다. 재생을 마친 뒤 다시 요청하세요.","preview"); }
        catch (Playback.DeviceException) { return Error(503,"합성 또는 재생 장치를 사용할 수 없습니다.","device"); }
        catch (WorkerUnavailable e) { return Error(503,e.Message,"worker"); }
        catch (HttpPcm.DeliveryException) { return Error(503,"PCM 전송이 중단됐습니다.","pcm-delivery"); }
        catch (IOException) { return Error(503,"합성 또는 재생 장치를 사용할 수 없습니다."); }
        catch (Exception) { return Error(500,"합성 처리 실패"); }
        finally { if (cloudSlot) Interlocked.Decrement(ref cloudPending); }
    }

    int stopping;
    internal void RequestStop()
    {
        if (Interlocked.Exchange(ref stopping,1)!=0) return;
        stop.Cancel();
        listener.Close();
    }

    public void Dispose()
    {
        RequestStop();
        try { loop?.GetAwaiter().GetResult(); }
        finally
        {
            jobs.Writer.TryComplete();
            cloudAudio.Writer.TryComplete();
            consumer?.GetAwaiter().GetResult();
            cloudConsumer?.GetAwaiter().GetResult();
            stop.Dispose();
        }
    }
}
