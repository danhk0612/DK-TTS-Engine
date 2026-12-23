using System.Runtime.InteropServices;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

record Settings(string Name, int Threads, int Speaker)
{
    internal bool CloudOnly => Name==Preferences.CloudEngine;
}
record Command(string Mode, Settings Settings, Request? Input = null, bool Play = false, int Port = 18765);
record Reply(string? Value = null, string? Error = null);

sealed partial class Resident(string root, Playback? device = null) : IDisposable
{
    static readonly string Name = $"DK-TTS-Engine-v2-{WindowsIdentity.GetCurrent().User!.Value}-{Process.GetCurrentProcess().SessionId}";
    static readonly string Owner = @"Local\" + Name;
    const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    readonly Playback playback = device ?? new Playback();
    readonly Lock synthesis = new();
    readonly Lock metrics = new();
    sealed record Active(Settings Settings,string Id);
    volatile Active? generating;
    volatile HttpTts? http;
    volatile bool shuttingDown;
    int playFailures;
    sealed record Issue(DateTimeOffset at,string kind,int? httpStatus,string? provider,bool fallback,bool partial);
    readonly Queue<Issue> recentIssues=new();
    volatile Issue? lastIssue;
    void Report(string kind,int? status=null,string? provider=null,bool fallback=false,bool partial=false)
    {
        lock (metrics)
        {
            lastIssue=new(DateTimeOffset.UtcNow,kind,status,provider,fallback,partial);
            if (recentIssues.Count>=8) recentIssues.Dequeue();
            recentIssues.Enqueue(lastIssue);
        }
    }
    volatile Engine? engine;
    volatile Settings? current;
    int loads, calls, hits, failed, cleanupErrors;
    readonly WorkerHealth health = new();

    void Cleanup()
    {
        try
        {
            var prefs = Preferences.Load(root);
            if (prefs.AutoCleanup) Retention.Sweep(root,prefs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Interlocked.Increment(ref cleanupErrors);
            Report("cleanup");
        }
    }

    static async Task Send<T>(Stream pipe, T message)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        using var limit = new CancellationTokenSource(5000);
        await pipe.WriteAsync(BitConverter.GetBytes(body.Length), limit.Token);
        await pipe.WriteAsync(body, limit.Token);
    }

    static async Task<T> Read<T>(Stream pipe, CancellationToken token)
    {
        byte[] prefix = new byte[4];
        await pipe.ReadExactlyAsync(prefix, token);
        int length = BitConverter.ToInt32(prefix);
        if (length is <= 0 or > 16384) throw new InvalidDataException("요청 크기 오류");
        byte[] body = new byte[length];
        await pipe.ReadExactlyAsync(body, token);
        return JsonSerializer.Deserialize<T>(body) ?? throw new InvalidDataException("요청 형식 오류");
    }

    [DllImport("kernel32.dll")]
    static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")]
    static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    static Process Launch()
    {
        // Redirected CLI pipes must reach EOF as soon as this client exits.
        foreach (int id in new[] { -10, -11, -12 })
            SetHandleInformation(GetStdHandle(id), 1, 0);
        var exe = Path.Combine(AppContext.BaseDirectory, "DK-TTS-Engine.exe");
        var start = new ProcessStartInfo(exe, "--mode serve") {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        return Process.Start(start) ?? throw new IOException("상주 프로세스 시작 실패");
    }

    static void Connect(NamedPipeClientStream pipe, bool autoStart, CancellationToken token)
    {
        using var gate = new Mutex(false, Owner+"-start");
        try
        {
            if (!gate.WaitOne(30000)) throw new TimeoutException("연결 대기 시간 초과");
        }
        catch (AbandonedMutexException) { }
        try
        {
            bool running = Mutex.TryOpenExisting(Owner, out var handle);
            handle?.Dispose();
            if (!running && !autoStart) throw new IOException("실행 중인 상주 엔진이 없습니다.");
            using var child = !running ? Launch() : null;
            var watch = Stopwatch.StartNew();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try { pipe.Connect(200); return; }
                catch (TimeoutException) when (watch.ElapsedMilliseconds < 30000)
                {
                    if (child?.HasExited == true || (running && !Mutex.TryOpenExisting(Owner, out handle)))
                        throw new IOException("상주 프로세스가 종료됐습니다.");
                    handle?.Dispose();
                }
            }
        }
        finally { gate.ReleaseMutex(); }
    }

    public static string? Call(Command command, CancellationToken token)
    {
        // Version 1.0.1 shares the pipe name but does not understand the newer HTTP policy.
        if (command.Mode is "http" or "start" or "render" && Mutex.TryOpenExisting(Owner,out var owner))
        {
            owner.Dispose();
            using (var state=JsonDocument.Parse(Call(new("status",command.Settings),token) ?? "{}"))
            {
                var root=state.RootElement;
                ProductBuild.CheckResident(root.TryGetProperty("version",out var version) ? version.GetString() : null,
                    root.TryGetProperty("edition",out var edition) ? edition.GetString() : null);
            }
        }
        using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut, Options, TokenImpersonationLevel.Identification);
        Connect(pipe, command.Mode is "render" or "start" or "http", token);
        Send(pipe, command).GetAwaiter().GetResult();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(command.Play || command.Mode=="stop" ? 15 : 2));
        var reply = Read<Reply>(pipe,deadline.Token).GetAwaiter().GetResult();
        if (reply.Error != null) throw new IOException(reply.Error);
        return reply.Value;
    }

    readonly Stopwatch uptime=Stopwatch.StartNew();
    int requests;
    double elapsedMs, generateMs, waveMs;
    long MemoryMiB(out int? workerPid)
    {
        using var self = Process.GetCurrentProcess();
        workerPid=null;
        long bytes=self.WorkingSet64;
        try
        {
            if (engine?.Worker is { HasExited:false } worker)
            {
                worker.Refresh();
                bytes+=worker.WorkingSet64;
                workerPid=worker.Id;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return bytes/1048576;
    }

    internal string Status()
    {
        // A status or playback control must not wait for an unresponsive model.
        var settings=current;
        var server=http;
        var defaults=server?.Settings;
        long memoryMiB=MemoryMiB(out var workerPid);
        lock (metrics) return JsonSerializer.Serialize(new {
            version=ProductBuild.Version, edition=Preferences.Edition,
            pid = Environment.ProcessId, workerPid,
            uptimeSec=(long)uptime.Elapsed.TotalSeconds, memoryMiB, requests, queued=playback.Queued,
            averageMs=requests==0 ? 0 : Math.Round(elapsedMs/requests,2),
            generateMs, waveMs, httpWriteMs=server?.WriteMs ?? 0,
            httpLimited=server?.Rate.Limited ?? 0, ipAllowed=server?.IpAllowed ?? 0, ipDenied=server?.IpDenied ?? 0, ipHistory=server?.IpHistory,
            cloudFallbacks=server?.Fallbacks ?? 0,
            pcmCompleted=server?.PcmCompleted ?? 0, pcmInterrupted=server?.PcmInterrupted ?? 0, pcmFirstMs=server?.PcmFirstMs ?? 0,
            openAiCalls=server?.Cloud?.OpenAiCalls ?? 0,
            cloudCalls=server?.Cloud?.Calls ?? 0, cloudHits=server?.Cloud?.Hits ?? 0, cloudJoined=server?.Joined ?? 0,
            httpWaiting=server?.Waiting ?? 0, httpQueueMs=Math.Round(server?.QueueMs ?? 0,2),
            loads, calls, hits, failed, cleanupErrors, lastIssue, recentIssues=recentIssues.Reverse().ToArray(), workerFailures=health.Failures,
            workerRecoveries=health.Recoveries, lastWorkerFailure=health.LastFailure,
            retryAfterMs=Math.Max(0,health.RetryAfter-Environment.TickCount64),
            engine = settings?.Name, threads = settings?.Threads, played = playback.Played,
            speaker = settings?.Speaker, httpPort = server?.Port, httpSecure=server?.Endpoint.Enabled ?? false,
            httpEngine = defaults?.Name, httpThreads = defaults?.CloudOnly==true ? null : defaults?.Threads,
            httpCloudOnly=defaults?.CloudOnly ?? false,
            httpSpeaker = defaults?.CloudOnly==true ? null : defaults?.Speaker, playFailures = Volatile.Read(ref playFailures)
        });
    }

    void Select(Settings settings,CancellationToken token=default)
    {
        if (EngineSpec.Find(settings.Name) is not { } spec ||
            settings.Threads is < 1 or > 2 || !spec.AcceptsSpeaker(settings.Speaker))
            throw new ArgumentException("지원하지 않는 엔진 설정입니다.");
        if (!Preferences.Engines.Contains(settings.Name)) throw new ArgumentException("이 패키지에 포함되지 않은 엔진입니다.");
        if (settings == current) { engine!.Prepare(token); return; }
        if (!Preferences.Available(settings.Name)) throw new IOException("모델 관리에서 먼저 다운로드하세요.");
        current = null;
        engine?.Dispose();
        engine = null;
        engine = new Engine(settings.Name,settings.Threads,settings.Speaker,health,token);
        current = settings;
        loads++;
    }

    // Selection, synthesis and queue insertion share one lock across both transports.
    string Render(Settings settings, Request input, Preferences options, CancellationToken token) =>
        RenderCore(settings,input,options,token,cache=>cache.Render(input,Path.Combine(root,"output",Guid.NewGuid()+".wav"),token,options.CacheEnabled));

    byte[] RenderWave(Settings settings, Request input, Preferences options, CancellationToken token) =>
        RenderCore(settings,input,options,token,cache=>cache.RenderWave(input,token,options.CacheEnabled));

    static string CacheId(string id,string text,string spoken) =>
        spoken==text ? id : id + "/dict/" +
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(spoken)));

    // Only immutable identity crosses the synthesis lock. A miss rejoins the queue.
    byte[]? TryConcurrentHit(Settings settings,Request input,CancellationToken token,Preferences options)
    {
        var active=generating;
        if (active==null || active.Settings!=settings || !options.CacheEnabled || input.Speaker!=settings.Speaker ||
            !EngineSpec.For(settings.Name).AcceptsSpeed(input.Speed)) return null;
        token.ThrowIfCancellationRequested();
        var watch=Stopwatch.StartNew();
        string id=CacheId(active.Id,input.Text,options.ApplyDictionary(input.Text));
        var cache=new Cache(Path.Combine(root,"cache"),id,_=>throw new InvalidOperationException());
        var wave=cache.TryReadWave(input,token);
        if (wave==null) return null;
        token.ThrowIfCancellationRequested();
        double ms=watch.Elapsed.TotalMilliseconds;
        lock (metrics)
        {
            requests++;
            hits++;
            elapsedMs+=ms;
            waveMs+=ms;
        }
        return wave;
    }

    T RenderCore<T>(Settings settings, Request input, Preferences options, CancellationToken token, Func<Cache,T> resolve)
    {
        if (input.Speaker != settings.Speaker) throw new ArgumentException("화자 불일치");
        if (!EngineSpec.For(settings.Name).AcceptsSpeed(input.Speed))
            throw new ArgumentException("Ppaso 속도는 0.80~1.20배입니다.");
        lock (metrics) requests++;
        var watch=Stopwatch.StartNew();
        try
        {
            // Same identity: use a verified whole sentence even during worker cooldown.
            // On a miss Generate launches or recovers the child. Explicit start still prepares it.
            token.ThrowIfCancellationRequested();
            // Supertonic receives Sid per utterance. Keep the loaded model when only that ID changes.
            if (current!=settings && !(current is { Name:"supertonic" } active &&
                settings.Name==active.Name && settings.Threads==active.Threads)) Select(settings,token);
            int before=calls;
            var spoken = options.ApplyDictionary(input.Text);
            string id=CacheId(engine!.Id,input.Text,spoken);
            double prior=generateMs;
            var cache = new Cache(Path.Combine(root,"cache"),id,r =>
            {
                generating=new Active(settings,engine.Id);
                calls++;
                var timer=Stopwatch.StartNew();
                try { return engine.Generate(r with { Text=spoken },token); }
                finally { generating=null; lock (metrics) generateMs+=timer.Elapsed.TotalMilliseconds; }
            });
            var wavTimer=Stopwatch.StartNew();
            try
            {
                T output=resolve(cache);
                if (calls==before) lock (metrics) hits++;
                return output;
            }
            finally { lock (metrics) waveMs+=Math.Max(0,wavTimer.Elapsed.TotalMilliseconds-(generateMs-prior)); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { failed++; throw; }
        finally { lock (metrics) elapsedMs+=watch.Elapsed.TotalMilliseconds; }
    }

    async Task ObservePlayback(Task completion)
    {
        try { await completion; }
        catch (OperationCanceledException) { }
        catch (Exception) { Interlocked.Increment(ref playFailures); Report("playback"); }
    }

    byte[]? RenderHttp(Settings settings, Request input, bool play, CancellationToken token, Preferences? snapshot=null,Action? authorize=null)
    {
        if (!play && generating!=null &&
            TryConcurrentHit(settings,input,token,snapshot ?? Preferences.Load(root)) is { } hit) return hit;
        while (!synthesis.TryEnter(50)) token.ThrowIfCancellationRequested();
        try
        {
            token.ThrowIfCancellationRequested();
            var options = snapshot ?? Preferences.Load(root);
            authorize?.Invoke();
            using var reservation=play ? playback.CheckAvailable(options) : null;
            var data = RenderWave(settings,input,options,token);
            token.ThrowIfCancellationRequested();
            if (!play) return data;
            authorize?.Invoke();
            _ = ObservePlayback(reservation!.Enqueue(data));
            return null;
        }
        finally { synthesis.Exit(); }
    }

    HttpTts CreateListener(Settings settings,int port,
        Func<CloudService,(string Key,long Stamp)?> credentials,HttpClient provider,OpenAiSpeech.Connect? connect=null)
    {
        var keys=new ApiKeys(credentials);
        var endpoint=Preferences.HttpSettings(root).Https;
        return new HttpTts(port,settings,root,RenderHttp,TryConcurrentHit,endpoint)
        {
            OnError=(status,kind,provider,partial)=>Report(kind,status,provider,partial:partial),
            OnFallback=kind=>Report(kind,null,"elevenlabs",true),
            Keys=keys,
            Cloud=new ElevenHttp(root,playback,task=>_ = ObservePlayback(task),keys,provider,endpoint,connect)
        };
    }

    internal void StartHttp(Settings settings, int port,CancellationToken token=default) =>
        StartHttpCore(settings,port,ServiceKeyStore.ReadVersioned,ElevenSpeech.Client,token);

    void StartHttpCore(Settings settings,int port,
        Func<CloudService,(string Key,long Stamp)?> credentials,HttpClient provider,CancellationToken token=default)
    {
        if (shuttingDown) throw new OperationCanceledException();
        if (port is < 1024 or > 65535) throw new ArgumentException("포트 범위 1024~65535");
        if (http!=null)
        {
            if (http.Port!=port || http.Endpoint!=Preferences.HttpSettings(root).Https)
                throw new ArgumentException("수신 주소나 포트를 변경하려면 먼저 --mode http-stop을 실행하세요.");
            if (settings.CloudOnly)
            {
                http.Update(settings);
                return;
            }
            if (http.Settings!=settings || current!=settings)
            {
                lock (synthesis)
                {
                    Select(settings,token);
                    http.Update(settings);
                }
            }
            return;
        }
        // Reserve the URL before changing the engine used by existing pipe clients.
        var listener=CreateListener(settings,port,credentials,provider);
        try
        {
            if (!settings.CloudOnly)
                lock (synthesis) Select(settings,token);
            listener.Begin();
            http = listener;
            if (shuttingDown) listener.RequestStop();
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    async Task Handle(NamedPipeServerStream pipe, Command command, CancellationToken token)
    {
        using (pipe)
        {
            string? undelivered = null;
            Reply reply;
            try
            {
                token.ThrowIfCancellationRequested();
                if (command.Mode == "status") reply = new(Status());
                else if (command.Mode == "play-stop") { playback.StopCurrent(); reply=new(Status()); }
                else if (command.Mode == "queue-clear") { playback.Clear(); reply=new(Status()); }
                else if (command.Mode == "start") { lock (synthesis) Select(command.Settings,token); reply = new(Status()); }
                else if (command.Mode == "http") { StartHttp(command.Settings,command.Port,token); reply = new(Status()); }
                else if (command.Mode == "http-stop") { http?.Dispose(); http=null; reply = new(Status()); }
                else if (command.Mode == "render" && command.Input != null)
                {
                    Task? completion = null;
                    try
                    {
                        var input = command.Input.Normalize();
                        lock (synthesis)
                        {
                            var options = Preferences.Load(root);
                            if (command.Play)
                            {
                                using var reservation=playback.CheckAvailable(options);
                                completion = reservation.Enqueue(RenderWave(command.Settings,input,options,token));
                            }
                            else undelivered = Render(command.Settings,input,options,token);
                        }
                    }
                    catch (Playback.QueueFullException) { Report("queue"); throw; }
                    catch (Playback.DeviceException) { Report("device"); throw; }
                    catch (ArgumentException) { Report("input"); throw; }
                    catch (OperationCanceledException) { throw; }
                    catch (WorkerUnavailable) { Report("worker"); throw; }
                    catch { Report("render"); throw; }
                    if (completion!=null)
                    {
                        try { await completion; }
                        catch (OperationCanceledException) { throw new IOException("재생이 취소되었습니다."); }
                        catch { Interlocked.Increment(ref playFailures); Report("playback"); throw; }
                    }
                    reply = new(undelivered);
                }
                else throw new ArgumentException("지원하지 않는 요청입니다.");
            }
            catch (Exception e)
            {
                if (e is not OperationCanceledException && !token.IsCancellationRequested)
                {
                    if (command.Mode=="start") Report(e is WorkerUnavailable ? "worker" : "engine-start");
                    if (command.Mode=="http") Report(e is WorkerUnavailable ? "worker" : "http-start");
                    if (command.Mode=="http-stop") Report("http-stop");
                }
                reply = new(Error: e is ArgumentException or InvalidDataException or IOException ? e.Message : "요청 처리 실패");
            }
            try { await Send(pipe,reply); }
            catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException)
            {
                if (undelivered != null) RemoveUndelivered(undelivered);
            }
        }
    }

    void RemoveUndelivered(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Interlocked.Increment(ref cleanupErrors);
            Report("cleanup");
        }
    }

    // Only the accept loop appends commands. Serialize each command until it
    // yields to reply delivery or playback, not until audio finishes playing.
    Task dispatch = Task.CompletedTask;
    Task Dispatch(NamedPipeServerStream pipe, Command command, CancellationToken token)
    {
        if (command.Mode is "status" or "play-stop" or "queue-clear")
            return Handle(pipe,command,token);
        var next=dispatch.ContinueWith(_=>Handle(pipe,command,token),CancellationToken.None,
            TaskContinuationOptions.None,TaskScheduler.Default);
        dispatch=next;
        return next.Unwrap();
    }

    public static void Serve(string root, CancellationToken token)
    {
        var owner = new Mutex(true,Owner,out bool created);
        if (!created) { owner.Dispose(); throw new IOException("이미 실행 중입니다."); }
        var pending = new List<Task>();
        NamedPipeServerStream? shutdown = null;
        try
        {
            using var host = new Resident(root);
            using var requests=CancellationTokenSource.CreateLinkedTokenSource(token);
            using var cleanup = new Timer(_ => host.Cleanup(),null,TimeSpan.Zero,TimeSpan.FromHours(1));
            bool firstRequest = true;
            while (!token.IsCancellationRequested)
            {
                pending.RemoveAll(t => t.IsCompleted);
                // Reserve one Windows pipe instance for the next accept.
                if (pending.Count>=254) { Task.WaitAny(pending.ToArray()); continue; }
                var pipe = new NamedPipeServerStream(Name,PipeDirection.InOut,NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,Options);
                try
                {
                    pipe.WaitForConnectionAsync(token).GetAwaiter().GetResult();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(5000);
                    var command = Read<Command>(pipe,timeout.Token).GetAwaiter().GetResult();
                    if (command.Mode == "stop") { shutdown = pipe; break; }
                    pending.Add(host.Dispatch(pipe,command,requests.Token));
                    if (firstRequest && command.Mode=="http")
                    {
                        pending[^1].GetAwaiter().GetResult();
                        if (host.http==null) break;
                    }
                    firstRequest = false;
                }
                catch (Exception e) when (e is IOException or JsonException or InvalidDataException or OperationCanceledException)
                {
                    pipe.Dispose();
                }
            }
            host.BeginShutdown();
            requests.Cancel();
            Task.WaitAll(pending.ToArray());
        }
        finally
        {
            owner.ReleaseMutex();
            owner.Dispose();
            if (shutdown != null)
            {
                using (shutdown) Send(shutdown,new Reply()).GetAwaiter().GetResult();
            }
        }
    }

    public static void Endurance(CancellationToken token)
    {
        var dir=Directory.CreateTempSubdirectory("dk-endurance-");
        try
        {
            using var host=new Resident(dir.FullName);
            var settings=new Settings("ppaso",2,0);
            var prefs=new Preferences { CacheEnabled=false };
            host.Select(settings);
            int pid=host.engine!.Worker!.Id;
            var clock=Stopwatch.StartNew();
            Console.WriteLine("requests,calls,elapsedMs,memoryMiB,workerFailures");
            for (int i=1;i<=10000;i++)
            {
                token.ThrowIfCancellationRequested();
                var input=new Request($"{i}번입니다.").Normalize();
                string path=host.Render(settings,input,prefs,token);
                if (!Audio.Valid(path) || host.engine.Worker!.Id!=pid || host.calls!=i)
                    throw new InvalidDataException($"연속 합성 실패 {i}");
                File.Delete(path);
                if (i==1 || i%250==0)
                    Console.WriteLine($"{i},{host.calls},{clock.ElapsedMilliseconds},{host.MemoryMiB(out _)},{host.health.Failures}");
            }
        }
        finally { dir.Delete(true); }
    }

    void BeginShutdown()
    {
        shuttingDown=true;
        playback.BeginShutdown();
        http?.RequestStop();
    }

    public void Dispose()
    {
        BeginShutdown();
        http?.Dispose();
        playback.Dispose();
        engine?.Dispose();
    }
}
