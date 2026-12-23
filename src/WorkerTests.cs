using System.Diagnostics;
using System.IO.Pipes;

static class WorkerTests
{
    public static void Simulated()
    {
        const string wait="time.sleep(60)";
        const string ready="o.write(b'OK');o.flush();sys.stdin.readline();";
        const string good=ready+"o.write(bytes([2,0,0,0,1,0]));o.flush();sys.stdin.readline()";
        foreach (string fault in new[]{"load","header","body","eof","both","reject","odd","oversize","cancelLoad","cancelPrepare","cancelRender"})
        {
            var children=new List<int>();
            var health=new WorkerHealth();
            Process Spawn()
            {
                var script = children.Count>0 && (fault!="both" || children.Count>=2) ? good : fault switch
                {
                    "load" or "cancelLoad" or "cancelPrepare"=>wait,
                    "odd"=>ready+"o.write(bytes([3,0,0,0]));o.flush();"+wait,
                    "oversize"=>ready+"o.write(bytes([255,255,255,127]));o.flush();"+wait,
                    "body"=>ready+"o.write(bytes([4,0,0,0,1]));o.flush();"+wait,
                    "eof"=>ready+"sys.exit()",
                    "reject"=>ready+"o.write(bytes(4));o.flush();sys.stdin.readline()",
                    _=>ready+wait
                };
                var info = new ProcessStartInfo("ppaso/local/python/python.exe") {
                    UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true, CreateNoWindow=true
                };
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add("import sys,time;o=sys.stdout.buffer;"+script);
                var child=Process.Start(info)!;
                children.Add(child.Id);
                return child;
            }
            var watch=Stopwatch.StartNew();
            using (var worker=new PpasoWorker(Spawn,health,800,450))
            {
                if (fault is not ("cancelLoad" or "cancelPrepare")) worker.Prepare();
                if (fault is "cancelLoad" or "cancelRender" or "cancelPrepare")
                {
                    using var cancel=new CancellationTokenSource(100);
                    using var engine=new Engine("test",worker);
                    try
                    {
                        if (fault=="cancelPrepare") engine.Prepare(cancel.Token);
                        else worker.Generate("취소",token:cancel.Token);
                        throw new Exception("취소 누락");
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                    if (worker.Child!=null || health.Failures!=0 || health.RetryAfter!=0 || children.Count!=1 ||
                        !worker.Generate("다음").SequenceEqual(new byte[]{1,0}) || children.Count!=2)
                        throw new Exception("취소 후 워커 복구 실패");
                }
                else if (fault=="both")
                {
                    for (int i=0;i<2;i++)
                    {
                        try { worker.Generate("시험"); throw new Exception("장애 누락"); }
                        catch (IOException) { }
                    }
                    if(children.Count!=2 || health.Failures!=2 || health.RetryAfter==0) throw new Exception("재시도 제한 실패");
                    health.RetryAfter=Environment.TickCount64-1;
                    if (!worker.Generate("다음").SequenceEqual(new byte[]{1,0}) || health.Recoveries!=1 ||
                        health.RetryAfter!=0 || children.Count!=3) throw new Exception("재시도 제한 해제 실패");
                }
                else if (fault=="reject")
                {
                    try { worker.Generate("시험"); throw new Exception("거절 누락"); }
                    catch (InvalidDataException) { }
                    if(children.Count!=1 || health.Failures!=0) throw new Exception("잘못된 재시도");
                }
                else if (!worker.Generate("시험").AsSpan().SequenceEqual(new byte[]{1,0}) ||
                         health.Failures!=1 || health.Recoveries!=1 || children.Count!=2)
                    throw new Exception("복구 실패");
            }
            foreach (int id in children)
            {
                try { using var p=Process.GetProcessById(id); if (!p.HasExited) throw new Exception("남은 작업 프로세스"); }
                catch (ArgumentException) { }
            }
            if (watch.Elapsed.TotalSeconds>8) throw new TimeoutException();
            Console.WriteLine($"PASS worker {fault} starts={children.Count} failures={health.Failures} recovered={health.Recoveries} ms={watch.ElapsedMilliseconds}");
        }
        var missing=Directory.CreateTempSubdirectory("dk-missing-");
        string cwd=Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory=missing.FullName;
            Directory.CreateDirectory("ppaso/local/model");
            File.WriteAllText("ppaso/model.sha256",new string('0',64)+"  missing.onnx");
            try { using var broken=new Engine("ppaso",2,0,probe:missing.FullName); throw new Exception("누락 모델 허용"); }
            catch (FileNotFoundException) { }
            File.WriteAllText("ppaso/local/model/missing.onnx","bad");
            try { using var broken=new Engine("ppaso",2,0,probe:missing.FullName); throw new Exception("손상 모델 허용"); }
            catch (InvalidDataException) { }
            Console.WriteLine("PASS missing and corrupted model rejected");
        }
        finally { Environment.CurrentDirectory=cwd; missing.Delete(true); }

    }

    public static void Run()
    {
        Simulated();
        var real = new WorkerHealth();
        using var model = new PpasoWorker(()=>PpasoWorker.Start(2),real);
        model.Prepare();
        var original = model.Child!;
        original.Kill();
        if (!original.WaitForExit(5000) || model.Generate("복구 시험").Length<1000 || real.Recoveries!=1)
            throw new Exception("실제 모델 재시작 실패");
        Console.WriteLine("PASS real worker restart");
    }
}

sealed partial class Resident
{
    static void CheckHttpRecovery(string path)
    {
        using var playing=new ManualResetEventSlim();
        using var host=new Resident(path,new Playback((_,token)=>{
            playing.Set();
            if (!token.WaitHandle.WaitOne(15000)) throw new TimeoutException();
            token.ThrowIfCancellationRequested();
        }));
        var settings=new Settings("ppaso",2,0);
        int starts=0;
        Process Spawn()
        {
            var info=new ProcessStartInfo("ppaso/local/python/python.exe") {
                UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true, CreateNoWindow=true
            };
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("import sys,time;o=sys.stdout.buffer;o.write(b'OK');o.flush();sys.stdin.readline();"+
                (++starts==1 ? "time.sleep(60)" : "o.write(bytes([2,0,0,0,2,0]));o.flush();sys.stdin.readline()"));
            return Process.Start(info)!;
        }
        host.engine=new Engine("http-recovery",new PpasoWorker(Spawn,host.health,2000,5000));
        host.current=settings;
        var cache=new Cache(Path.Combine(path,"cache"),host.engine.Id,_=>new Audio(22050,[1,0]));
        var expected=cache.RenderWave(new Request("cached"));
        using var probe=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        probe.Start();
        int port=((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var client=new HttpClient(new HttpClientHandler { UseProxy=false }) { Timeout=TimeSpan.FromSeconds(8) };
        async Task<byte[]> Post(string text,bool stopping=false)
        {
            using var body=new StringContent(System.Text.Json.JsonSerializer.Serialize(new {text}),System.Text.Encoding.UTF8,"application/json");
            try
            {
                using var response=await client.PostAsync($"http://127.0.0.1:{port}/api/tts",body);
                if (stopping && !response.IsSuccessStatusCode) return [];
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync();
            }
            catch (HttpRequestException) when (stopping) { return []; }
        }
        host.StartHttp(settings,port);
        using (var snapshot=System.Text.Json.JsonDocument.Parse(host.Status()))
        {
            var state=snapshot.RootElement;
            if (state.GetProperty("httpPort").GetInt32()!=port || state.GetProperty("httpEngine").GetString()!=settings.Name ||
                state.GetProperty("httpThreads").GetInt32()!=settings.Threads ||
                state.GetProperty("httpSpeaker").GetInt32()!=settings.Speaker ||
                state.GetProperty("speaker").GetInt32()!=settings.Speaker) throw new Exception("HTTP settings snapshot");
        }
        var blocked=Post("blocked",true);
        if (!SpinWait.SpinUntil(()=>host.generating!=null,2000)) throw new TimeoutException();
        var queued=Post("queued",true);
        if (!SpinWait.SpinUntil(()=>host.http!.Waiting==1,2000)) throw new TimeoutException();
        var timer=Stopwatch.StartNew();
        var warm=Post("cached").WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        double hit=timer.Elapsed.TotalMilliseconds;
        if (!warm.SequenceEqual(expected) || host.hits!=1) throw new Exception("concurrent hit failed");
        var active=host.playback.Enqueue([1]);
        if (!playing.Wait(1500)) throw new TimeoutException();
        var waiting=host.playback.Enqueue([2]);
        timer.Restart();
        using var limit=new CancellationTokenSource(8000);
        if (Submit(host,"http-stop",limit.Token).GetAwaiter().GetResult().Error!=null || host.http!=null)
            throw new Exception("HTTP stop failed");
        double shutdown=timer.Elapsed.TotalMilliseconds;
        if (active.IsCompleted || waiting.IsCompleted || host.playback.Queued!=1)
            throw new Exception("listener stop interrupted playback");
        if (shutdown>=2000 || blocked.Result.Length!=0 || queued.Result.Length!=0 ||
            host.engine.Worker!=null || host.health.Failures!=0 || starts!=1 || host.calls!=1)
            throw new Exception("shutdown did not cancel only the pending work");
        if (host.failed!=0 || host.lastIssue!=null) throw new Exception($"shutdown recorded as failure {host.failed} {host.lastIssue}");
        host.StartHttp(settings,port);
        timer.Restart();
        var burst=Task.WhenAll(Enumerable.Range(0,24).Select(_=>Post("next"))).GetAwaiter().GetResult();
        var next=burst[0];
        if (burst.Any(wave=>!wave.SequenceEqual(next)) || host.hits!=24 || host.http!.Waiting!=0)
            throw new Exception("restart burst mismatch");
        if (!Audio.Valid(next) || next[44]!=2 || starts!=2 || host.calls!=2 ||
            File.Exists(cache.PathFor(new("blocked"))) || File.Exists(cache.PathFor(new("queued"))))
            throw new Exception("stale audio after HTTP restart");
        Console.WriteLine($"PASS restart burst=24 calls=1 hits=23 identical WAV ms={timer.Elapsed.TotalMilliseconds:F2}");
        Console.WriteLine($"PASS loopback cache hit during worker stall ms={hit:F2}, shutdown ms={shutdown:F2}, restart clean");
        int prepared=starts;
        host.health.RetryAfter=Environment.TickCount64+10000;
        try
        {
            try { Post("cooldown").GetAwaiter().GetResult();throw new Exception("cooldown ignored"); }
            catch (HttpRequestException e) when (e.StatusCode==System.Net.HttpStatusCode.ServiceUnavailable) { }
            if (host.lastIssue is not { kind:"worker",httpStatus:503 } || starts!=prepared)
                throw new Exception($"missing worker diagnostic {host.lastIssue} starts={starts}");
        }
        finally { host.health.RetryAfter=0; }
        using var pending=host.playback.CheckAvailable(new());
        host.BeginShutdown();
        if (!waiting.IsCanceled || !SpinWait.SpinUntil(()=>active.IsCanceled,1000) || host.playback.Queued!=0)
            throw new Exception("shutdown drained playback");
        try { host.playback.Enqueue([3]); throw new Exception("new playback after shutdown"); }
        catch (IOException) { }
        try { pending.Enqueue([4]); throw new Exception("late handoff after shutdown"); }
        catch (IOException) { }
        Console.WriteLine("PASS HTTP stop preserves playback, full shutdown cancels active and queued audio");
    }

    static async Task<Reply> Submit(Resident host,string mode,CancellationToken token)
    {
        string name="dk-control-"+Guid.NewGuid().ToString("N");
        using var server=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,Options);
        using var client=new NamedPipeClientStream(".",name,PipeDirection.InOut,Options);
        var connected=server.WaitForConnectionAsync(token);
        client.Connect(1000);
        connected.GetAwaiter().GetResult();
        var done=host.Dispatch(server,new Command(mode,new Settings("invalid",1,0)),token);
        var reply=await Read<Reply>(client,token);
        await done;
        return reply;
    }

    static void CheckPipeControls(string path)
    {
        using var playing=new ManualResetEventSlim();
        using var host=new Resident(path,new Playback((_,token)=>{
            playing.Set();
            if (!token.WaitHandle.WaitOne(5000)) throw new TimeoutException();
            token.ThrowIfCancellationRequested();
        }));
        using var limit=new CancellationTokenSource(8000);
        var active=host.playback.Enqueue([1]);
        if (!playing.Wait(1500)) throw new TimeoutException();
        var queued=host.playback.Enqueue([2]);
        Task<Reply> blocked;
        lock (host.synthesis)
        {
            blocked=Submit(host,"start",limit.Token);
            foreach (string control in new[]{"status","queue-clear","play-stop"})
                if (Submit(host,control,limit.Token).WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult().Error!=null)
                    throw new Exception("control error");
            if (blocked.IsCompleted || !queued.IsCanceled || !SpinWait.SpinUntil(()=>active.IsCanceled,1000))
                throw new Exception("control blocked behind synthesis");
        }
        if (blocked.GetAwaiter().GetResult().Error==null) throw new Exception("invalid setting accepted");
        if (host.lastIssue?.kind!="engine-start") throw new Exception("missing engine-start diagnostic");
        Console.WriteLine("PASS isolated pipe controls during blocked selection, queued and active playback canceled");
    }

    public static void RecoveryTests()
    {
        var temp=Directory.CreateTempSubdirectory("dk-recovery-");
        try
        {
            CheckPipeControls(temp.FullName);
            CheckHttpRecovery(temp.FullName);
            using var host=new Resident(temp.FullName, new Playback((_,_)=>throw new Exception()));
            var settings=new Settings("ppaso",2,0);
            var input=new Request("캐시 복구 시험");
            var prefs=new Preferences { CacheEnabled=true };
            int starts=0;
            var worker=new PpasoWorker(()=>{ starts++; throw new IOException("offline"); },host.health);
            host.engine=new Engine("test-recovery",worker);
            host.current=settings;
            var cache=new Cache(Path.Combine(temp.FullName,"cache"),host.engine.Id,_=>new Audio(22050,[1,0]));
            var expected=cache.RenderWave(input);
            var errors=new List<string>();
            try { host.RenderHttp(settings,new("첫 장애"),false,default,prefs); throw new Exception("missing failure"); }
            catch (WorkerUnavailable) { }
            if (starts!=2 || host.health.RetryAfter==0) throw new Exception("missing cooldown");
            try
            {
                var hit=host.RenderHttp(settings,input,false,default,prefs);
                if (hit==null || !hit.SequenceEqual(expected) || host.hits!=1) errors.Add("invalid hit");
            }
            catch (IOException) { errors.Add("cooldown blocked warm cache"); }
            foreach (var miss in new[]{input with {Speed=0.9f},new Request("캐시"),new Request("다른 문장")})
            {
                try { host.RenderHttp(settings,miss,false,default,prefs); throw new Exception("wrong cache key"); }
                catch (IOException) { }
            }
            if (starts!=2 || host.health.Recoveries!=0) throw new Exception("spurious restart");
            foreach (var changed in new[]{prefs with { CacheEnabled=false },prefs with { Pronunciations="캐시=저장" }})
            {
                try { host.RenderHttp(settings,input,false,default,changed); throw new Exception("unexpected hit"); }
                catch (IOException) { }
            }
            string locked=Path.Combine(temp.FullName,"undelivered.wav");
            using (File.Create(locked)) host.RemoveUndelivered(locked);
            host.RemoveUndelivered(locked);
            if (host.cleanupErrors!=1 || host.lastIssue?.kind!="cleanup" || File.Exists(locked))
                throw new Exception("undelivered cleanup recovery failed");
            Task<string> status;
            lock (host.synthesis)
            {
                status=Task.Run(host.Status);
                if (!status.Wait(1000)) errors.Add("status blocked by synthesis");
                using var cancel=new CancellationTokenSource();
                using var entered=new ManualResetEventSlim();
                var pending=Task.Run(()=>{
                    entered.Set();
                    try { host.RenderHttp(settings,input,false,cancel.Token,prefs); }
                    catch (OperationCanceledException) { return true; }
                    return false;
                });
                if (!entered.Wait(1000)) throw new TimeoutException();
                cancel.CancelAfter(100);
                if (!pending.Wait(1000) || !pending.Result) errors.Add("HTTP stop blocked behind pipe synthesis");
            }
            status.GetAwaiter().GetResult();
            if (errors.Count!=0) throw new Exception(string.Join(", ",errors));
            Console.WriteLine("PASS cooldown cache, distinct keys, status while busy, canceled HTTP lock wait, cleanup retry");
        }
        finally { temp.Delete(true); }
    }
}
