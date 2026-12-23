using System.Text.Json;

static class Tests
{
    public static void HostTests()
    {
        CheckPlayback();
        var temp=Directory.CreateTempSubdirectory("dk-http-unit-");
        try
        {
            using var probe=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
            probe.Start();
            int port=((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var client=new HttpClient(new HttpClientHandler { UseProxy=false }) { Timeout=TimeSpan.FromSeconds(10) };
            CheckHttpQueue(client,temp.FullName,port);
            CheckBodyTimeout(port,temp.FullName).GetAwaiter().GetResult();
            byte[] expected=new Audio(22050,[1,0]).ToWave();
            int calls=0;
            using var http=new HttpTts(port,new("ppaso",2,0),temp.FullName,(_,input,_,_,_,_)=>{
                Interlocked.Increment(ref calls);
                if (input.Text=="fail") throw new IOException("test");
                if (input.Text=="default" && input.Speed!=1.1f || input.Text=="override" && input.Speed!=0.9f)
                    throw new Exception("HTTP 속도 변경 실패");
                return expected;
            });
            http.Begin();
            byte[] Post(string text,int status=200,float? speed=null)
            {
                using var body=new StringContent(JsonSerializer.Serialize(new {text,speed}),System.Text.Encoding.UTF8,"application/json");
                using var response=client.PostAsync($"http://127.0.0.1:{port}/api/tts",body).GetAwaiter().GetResult();
                if ((int)response.StatusCode!=status) throw new Exception("unexpected HTTP status");
                return response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            }
            Post("fail",503);
            if (!Post("next").SequenceEqual(expected) || calls!=2) throw new Exception("HTTP recovery failed");
            Console.WriteLine("PASS loopback 503 then 200 after simulated failure");
            http.Update(new Settings("windows",1,0));
            new Preferences { Engine="windows", Speed=1.1f }.Save(temp.FullName);
            Post("default");
            Post("override",speed:0.9f);
            Console.WriteLine("PASS HTTP changed speed default and explicit request override");
            foreach (int n in new[]{1,8,15,16})
                CheckSlowBody(client,port,()=>Post("3층입니다."),n);
        }
        finally { temp.Delete(true); }
    }

    static void CheckDeviceNames()
    {
        (uint Id,string Name)[] devices=[(2,"USB"),(7,"USB"),(4,"HDMI")];
        string[] names=devices.Select(d=>d.Name).ToArray();
        if (WaveDevice.OutputLabel("",[])!="검색된 출력 장치 없음" ||
            WaveDevice.OutputLabel("",names)!="Windows 기본 장치" ||
            WaveDevice.OutputLabel("USB",names)!="[동명] USB" ||
            WaveDevice.OutputLabel("HDMI",[])!="[미연결] HDMI" ||
            WaveDevice.OutputLabel("HDMI",names)!="HDMI" ||
            WaveDevice.OutputLabel("Windows 기본 장치",["Windows 기본 장치"])!="[장치] Windows 기본 장치")
            throw new Exception("출력 장치 표시 오류");
        if (WaveDevice.Match("",devices)!=uint.MaxValue || WaveDevice.Match("HDMI",devices)!=4 ||
            WaveDevice.Match("USB",devices.Skip(1))!=7)
            throw new Exception("출력 장치 매칭 실패");
        foreach (var list in new[]{devices,devices.Reverse().ToArray(),devices[2..]})
        {
            try { WaveDevice.Match("USB",list); throw new Exception("동명 또는 분리 장치 임의 선택"); }
            catch (IOException) { }
        }
        Console.WriteLine("PASS default, unique, duplicate, reversed, disconnected and reconnected device names");
    }

    static void CheckVolume()
    {
        short[] samples = [short.MinValue,-12345,-1,0,1,12345,short.MaxValue];
        byte[] pcm = samples.SelectMany(s => BitConverter.GetBytes(s)).ToArray();
        var original = new Audio(22050,pcm).ToWave();
        var saved = original.ToArray();
        foreach (int volume in new[] {0,25,50,100})
        {
            byte[] copy = WaveDevice.Scale(original,volume);
            if (ReferenceEquals(copy,original) || !saved.SequenceEqual(original) ||
                !copy.AsSpan(0,44).SequenceEqual(saved.AsSpan(0,44)) ||
                !copy.AsSpan(44+pcm.Length,8).SequenceEqual(saved.AsSpan(44+pcm.Length,8)))
                throw new Exception("음량 변경 시 원본 또는 WAV 헤더 손상");
            for (int i=0; i<samples.Length; i++)
                if (BitConverter.ToInt16(copy,44+i*2)!=samples[i]*volume/100)
                    throw new Exception($"PCM16 음량 변환 오류 {volume}%");
            // Audio.Valid rejects silence. Verify the integrity chunk directly even at 0%.
            var hash = System.Security.Cryptography.SHA256.HashData(copy.AsSpan(0,copy.Length-32));
            if (!copy.AsSpan(copy.Length-32).SequenceEqual(hash) || (volume!=0 && !Audio.Valid(copy)))
                throw new Exception($"음량 변경 후 WAV 무결성 오류 {volume}%");
        }
        Console.WriteLine("PASS PCM16 volume 0/25/50/100, integrity and unchanged original");
    }

    static void CheckQueueLimit()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var observed = new List<byte[]>();
        using var playback = new Playback((wave,token) =>
        {
            observed.Add(wave);
            if (observed.Count==1)
            {
                started.Set();
                if (!release.Wait(5000,token)) throw new TimeoutException();
            }
            if (observed.Count==22) throw new IOException("simulated device failure");
        });

        static byte[] Wave(int id) => new Audio(22050,[(byte)id,0]).ToWave();
        var first = Wave(1);
        var active = playback.Enqueue(first);
        // Distinct arrays with identical audio make duplicate request order observable.
        var pending = Enumerable.Range(0,32).Select(i => Wave(i<10 ? 2 : i+3)).ToArray();
        Task[] tasks;
        try
        {
            if (!started.Wait(3000)) throw new TimeoutException();
            tasks = pending.Select(w => playback.Enqueue(w)).ToArray();
            try { playback.CheckAvailable(new()); throw new Exception("합성 전 대기열 초과 검사 누락"); }
            catch (IOException) { }
            try { playback.Enqueue(Wave(100)); throw new Exception("대기열 초과 요청 수락"); }
            catch (IOException) { }
            if (playback.Queued!=32 || active.IsCompleted || tasks.Any(t => t.IsCompleted))
                throw new Exception("재생 중 대기 수 오류");
        }
        finally { release.Set(); }
        active.GetAwaiter().GetResult();
        try { Task.WaitAll(tasks); throw new Exception("모의 장치 장애 누락"); }
        catch (AggregateException e) when (e.InnerExceptions.Count==1 && e.InnerException is IOException && tasks[20].IsFaulted) { }
        using var reservation=playback.CheckAvailable(new());
        var last = Wave(101);
        reservation.Enqueue(last).GetAwaiter().GetResult();
        if (!observed.SequenceEqual(pending.Prepend(first).Append(last)) ||
            playback.Played!=33 || playback.Queued!=0)
            throw new Exception("대기열 순서 또는 장애 복구 오류");
        Console.WriteLine("PASS playback FIFO same=10 different=10 queued=32 overflow rejected and recovered (fake device)");
    }

    static void CheckPlayback()
    {
        CheckDeviceNames();
        CheckVolume();
        CheckQueueLimit();
        var order = new List<byte>();
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var queue = new Playback((data,token) =>
        {
            order.Add(data[0]);
            if (data[0]==1)
            {
                ready.Set();
                if (!release.Wait(5000)) throw new TimeoutException();
            }
            if (data[0]==3) throw new IOException("test");
        });
        Task first = queue.Enqueue([1]);
        if (!ready.Wait(5000)) throw new TimeoutException();
        var rest = new byte[] {2,2,3,4}.Select(id => queue.Enqueue([id])).ToArray();
        release.Set();
        first.GetAwaiter().GetResult();
        try { Task.WaitAll(rest); throw new Exception("재생 오류 누락"); }
        catch (AggregateException ex) when (ex.InnerExceptions.Count==1 && ex.InnerException is IOException) { }
        if (!order.SequenceEqual(new byte[] {1,2,2,3,4}) || queue.Played!=4)
            throw new Exception("재생 순서 또는 횟수 오류");
        ready.Reset();
        using var other = new Playback((wave,token) => {
            ready.Set();
            if (!token.WaitHandle.WaitOne(5000)) throw new TimeoutException();
            token.ThrowIfCancellationRequested();
        });
        var current = other.Enqueue([1]);
        if (!ready.Wait(3000)) throw new TimeoutException();
        var waiting = other.Enqueue([2]);
        other.Clear();
        if (!waiting.IsCanceled || current.IsCompleted || other.Queued!=0) throw new Exception("대기열 취소 실패");
        other.StopCurrent();
        if (!SpinWait.SpinUntil(()=>current.IsCanceled,3000)) throw new Exception("재생 취소 실패");
        Console.WriteLine("PASS playback stop and queue clear");
        Console.WriteLine("PASS playback FIFO duplicate recovery (fake device)");
    }

    sealed class DelayedBody : HttpContent
    {
        readonly byte[] json=JsonSerializer.SerializeToUtf8Bytes(new { text="3층입니다." });
        public readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Continue=new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DelayedBody() => Headers.ContentType=new("application/json");
        protected override bool TryComputeLength(out long length) { length=json.Length; return true; }
        protected override async Task SerializeToStreamAsync(Stream stream,System.Net.TransportContext? context)
        {
            await stream.WriteAsync(json.AsMemory(0,1));
            await stream.FlushAsync();
            Started.TrySetResult();
            await Continue.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await stream.WriteAsync(json.AsMemory(1));
        }
    }

    static void CheckSlowBody(HttpClient client,int port,Func<byte[]> ready,int count)
    {
        var bodies=Enumerable.Range(0,count).Select(_=>new DelayedBody()).ToArray();
        var pending=bodies.Select(body=>client.PostAsync($"http://127.0.0.1:{port}/api/tts",body)).ToArray();
        var timer=new System.Diagnostics.Stopwatch();
        try
        {
            if (!Task.WhenAll(bodies.Select(b=>b.Started.Task)).Wait(2000))
                throw new TimeoutException("본문 전송 준비 지연");
            Thread.Sleep(150);
            timer.Start();
            bool saturated=count==16;
            double heldMs=0;
            var normal=Task.Run(ready);
            if (saturated)
            {
                if (normal.Wait(250)) throw new Exception("HTTP 동시 처리 상한 초과");
                heldMs=timer.Elapsed.TotalMilliseconds;
                bodies[0].Continue.TrySetResult();
            }
            var immediate=normal.GetAwaiter().GetResult();
            timer.Stop();
            if (pending.Skip(saturated ? 1 : 0).Any(t=>t.IsCompleted) || timer.ElapsedMilliseconds>=2000)
                throw new Exception($"미완료 본문 {count}건이 정상 요청을 차단했습니다. {timer.ElapsedMilliseconds} ms");
            foreach (var body in bodies) body.Continue.TrySetResult();
            foreach (var task in pending)
            {
                using var response=task.GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode || !immediate.SequenceEqual(response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()))
                    throw new Exception("지연된 응답 불일치");
            }
            double totalMs=timer.Elapsed.TotalMilliseconds;
            Console.WriteLine($"PASS incomplete bodies={count} totalMs={totalMs:F2} heldMs={heldMs:F2} responseMs={totalMs-heldMs:F2}");
        }
        finally
        {
            foreach (var body in bodies) { body.Continue.TrySetResult(); body.Dispose(); }
        }
    }

    static async Task CheckBodyTimeout(int port,string root)
    {
        // Raw loopback clients keep a body unfinished without a client-side timeout.
        var wave=new Audio(22050,[1,0]).ToWave();
        int calls=0;
        using var server=new HttpTts(port,new Settings("ppaso",2,0),root,(_,_,_,_,_,_)=>{
            Interlocked.Increment(ref calls);
            return wave;
        });
        server.Begin();
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token=limit.Token;
        var sockets=new List<System.Net.Sockets.TcpClient>();
        var replies=new List<Task<string?>>();
        string host=$"127.0.0.1:{port}";
        var prefix=System.Text.Encoding.ASCII.GetBytes(
            $"POST /api/tts HTTP/1.1\r\nHost: {host}\r\nContent-Type: application/json\r\nContent-Length: 12\r\nConnection: close\r\n\r\n{{");
        async Task<string?> ReadStatus(Stream stream)
        {
            using var reader=new StreamReader(stream,leaveOpen:true);
            return await reader.ReadLineAsync(token);
        }
        try
        {
            for (int i=0;i<16;i++)
            {
                var socket=new System.Net.Sockets.TcpClient();
                sockets.Add(socket);
                await socket.ConnectAsync(System.Net.IPAddress.Loopback,port,token);
                var stream=socket.GetStream();
                await stream.WriteAsync(prefix,token);
                replies.Add(ReadStatus(stream));
            }
            while (server.Reading!=16) await Task.Delay(5,token);
            using var client=new HttpClient(new HttpClientHandler { UseProxy=false });
            using var body=new StringContent("{\"text\":\"1\"}",System.Text.Encoding.UTF8,"application/json");
            var timer=System.Diagnostics.Stopwatch.StartNew();
            using var response=await client.PostAsync($"http://{host}/api/tts",body,token);
            var audio=await response.Content.ReadAsByteArrayAsync(token);
            timer.Stop();
            var statuses=await Task.WhenAll(replies);
            if (statuses.Any(s=>s?.StartsWith("HTTP/1.1 408 ")!=true) || server.Reading!=0 ||
                timer.ElapsedMilliseconds<4000 || timer.ElapsedMilliseconds>=9000 ||
                !response.IsSuccessStatusCode || !audio.SequenceEqual(wave) || calls!=1)
                throw new Exception($"HTTP 본문 제한 후 복구 실패 {timer.ElapsedMilliseconds} ms, calls={calls}");
            Console.WriteLine($"PASS incomplete timeouts=16 status=408 recoveryMs={timer.ElapsedMilliseconds} calls={calls}");
        }
        finally { foreach (var socket in sockets) socket.Dispose(); }
    }

    static void CheckHttpQueue(HttpClient client,string root,int port)
    {
        var order=new List<string>();
        using var started=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        var wave=new Audio(22050,[1,0]).ToWave();
        string url=$"http://127.0.0.1:{port}/api/tts";
        async Task Post(int n,bool expectStop)
        {
            using var body=new StringContent(JsonSerializer.Serialize(new { text=n.ToString() }),
                System.Text.Encoding.UTF8,"application/json");
            try
            {
                using var response=await client.PostAsync(url,body);
                if (!expectStop) response.EnsureSuccessStatusCode();
            }
            catch (HttpRequestException) when (expectStop) { }
            catch (OperationCanceledException) when (expectStop) { }
        }
        foreach (bool shutdown in new[]{false,true})
        {
            started.Reset();
            release.Reset();
            order.Clear();
            var tasks=new List<Task>();
            using (var server=new HttpTts(port,new Settings("ppaso",2,0),root,(model,input,play,token,prefs,_)=>{
                bool changed=int.Parse(input.Text)>=4;
                if (model!=(changed ? new Settings("windows",1,3) : new Settings("ppaso",2,0)) ||
                    input.Speaker!=model.Speaker)
                    throw new Exception("HTTP 대기 중 엔진 또는 화자 변경");
                order.Add(input.Text);
                if (order.Count==1)
                {
                    started.Set();
                    if (!release.Wait(4000,token)) throw new TimeoutException();
                }
                return wave;
            }))
            {
                server.Begin();
                tasks.Add(Post(0,shutdown));
                if (!started.Wait(2000)) throw new TimeoutException("HTTP 처리 시작 지연");
                for (int i=1;i<8;i++)
                {
                    if (i==4) server.Update(new Settings("windows",1,3));
                    tasks.Add(Post(i,shutdown));
                    if (!SpinWait.SpinUntil(()=>server.Waiting==i,1500)) throw new TimeoutException("HTTP 대기열 검사 실패");
                }
                if (!shutdown)
                {
                    release.Set();
                    Task.WaitAll(tasks.ToArray());
                    if (server.QueueMs<=0 || !order.SequenceEqual(Enumerable.Range(0,8).Select(n=>n.ToString())))
                        throw new Exception("HTTP 처리 순서 오류");
                }
            }
            if (shutdown)
            {
                Task.WaitAll(tasks.ToArray());
                if (order.Count!=1) throw new Exception("종료 중 대기 요청 실행");
            }
        }
        Console.WriteLine("PASS HTTP validated FIFO across model changes, active cancellation and seven queued requests stopped");
    }

    public static void HttpPlayback(string root, int port)
    {
        string dir = Path.Combine(root,"tests",Guid.NewGuid().ToString());
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var played = new List<byte[]>();
        var device = new Playback((wave,token) =>
        {
            played.Add(wave);
            started.Set();
            if (!release.Wait(10000)) throw new TimeoutException();
        });
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        byte[] Post(string text, string action)
        {
            using var content = new StringContent(JsonSerializer.Serialize(new { text, action }),
                System.Text.Encoding.UTF8, "application/json");
            using var response = client.PostAsync($"http://127.0.0.1:{port}/api/tts",content).GetAwaiter().GetResult();
            var data = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (action=="play")
            {
                if ((int)response.StatusCode!=202 || !JsonDocument.Parse(data).RootElement.GetProperty("accepted").GetBoolean())
                    throw new Exception("재생 수락 응답 오류");
            }
            else if ((int)response.StatusCode!=200) throw new Exception("오디오 응답 오류");
            return data;
        }

        try
        {
            Directory.CreateDirectory(dir);
            string blocked=Path.Combine(dir,"output");
            File.WriteAllText(blocked,"untouched");
            CheckHttpQueue(client,dir,port);
            CheckBodyTimeout(port,dir).GetAwaiter().GetResult();
            using var host = new Resident(dir,device);
            host.StartHttp(new Settings("ppaso",2,0),port);
            try
            {
                Post("3층입니다.","play");
                if (!started.Wait(3000)) throw new TimeoutException();
                // Keep the active item blocked so capacity is deterministic.
                var cached=Post("3층입니다.","audio");
                var waiting=Enumerable.Range(0,32).Select(_=>device.Enqueue(cached)).ToArray();
                using (var content=new StringContent(JsonSerializer.Serialize(new { text="99층입니다.",action="play" }),
                    System.Text.Encoding.UTF8,"application/json"))
                {
                    var timer=System.Diagnostics.Stopwatch.StartNew();
                    using var rejected=client.PostAsync($"http://127.0.0.1:{port}/api/tts",content).GetAwaiter().GetResult();
                    timer.Stop();
                    int files=Directory.GetFiles(Path.Combine(dir,"cache"),"*.wav").Length;
                    Console.WriteLine($"queue full status={(int)rejected.StatusCode} files={files} elapsedMs={timer.Elapsed.TotalMilliseconds:F2}");
                    if ((int)rejected.StatusCode!=503 || files!=1 || device.Queued!=32)
                        throw new Exception("포화된 대기열에서 불필요한 합성 또는 잘못된 응답");
                    using var failure=JsonDocument.Parse(rejected.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult());
                    if (failure.RootElement.GetProperty("accepted").GetBoolean() ||
                        failure.RootElement.GetProperty("error").GetString()!=new Playback.QueueFullException().Message)
                        throw new Exception("대기열 포화 사유 누락");
                    if (!cached.SequenceEqual(Post("3층입니다.","audio")))
                        throw new Exception("대기열 포화 중 오디오 반환 실패");
                    using var state=JsonDocument.Parse(host.Status());
                    var issue=state.RootElement.GetProperty("lastIssue");
                    if (issue.GetProperty("kind").GetString()!="queue" || issue.GetProperty("httpStatus").GetInt32()!=503 ||
                        issue.EnumerateObject().Count()!=3 || !issue.GetProperty("at").TryGetDateTimeOffset(out _))
                        throw new Exception("대기열 거부 진단 누락");
                    Console.WriteLine("PASS last HTTP 503 queue diagnosis retained after audio success");
                }
                device.Clear();
                if (waiting.Any(task=>!task.IsCanceled) || device.Queued!=0 || device.Played!=0)
                    throw new Exception("재생 중 대기열 비우기 실패");
                Post("3층입니다.","play");
                Post("4층입니다.","play");
                var a = Post("3층입니다.","audio");
                var b = Post("4층입니다.","audio");
                CheckSlowBody(client,port,()=>Post("3층입니다.","audio"),1);
                CheckSlowBody(client,port,()=>Post("3층입니다.","audio"),8);
                CheckSlowBody(client,port,()=>Post("3층입니다.","audio"),15);
                CheckSlowBody(client,port,()=>Post("3층입니다.","audio"),16);
                if (a.SequenceEqual(b) || device.Played!=0) throw new Exception("재생 중 파일 반환 오류");
                new Preferences { Pronunciations="DK=3층" }.Save(dir);
                var d=Post("DK입니다.","audio");
                if (!Post("DK입니다.","audio").SequenceEqual(d)) throw new Exception("사전 캐시 실패");
                new Preferences { Pronunciations="DK=4층" }.Save(dir);
                if (Post("DK입니다.","audio").SequenceEqual(d) || Directory.GetFiles(Path.Combine(dir,"cache"),"*.wav").Length!=4)
                    throw new Exception("사전 변경 캐시 실패");
                Console.WriteLine("PASS dictionary whole-request keys");
                new Preferences { CacheEnabled=false }.Save(dir);
                var uncached=Post("5층입니다.","audio");
                if (!Audio.Valid(uncached) || Directory.GetFiles(Path.Combine(dir,"cache"),"*.wav").Length!=4 ||
                    File.ReadAllText(blocked)!="untouched") throw new Exception("HTTP 출력 사본 생성 오류");
                Console.WriteLine("PASS HTTP and playback with blocked output, bypass without cache writes");
                release.Set();
                if (!SpinWait.SpinUntil(() => device.Played==3,3000) ||
                    !a.SequenceEqual(played[0]) || !a.SequenceEqual(played[1]) || !b.SequenceEqual(played[2]))
                    throw new Exception("HTTP 재생 순서 오류");
            }
            finally { release.Set(); }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }
        Console.WriteLine("PASS HTTP 202 before completion, duplicate FIFO, audio while playing (fake device)");
    }

    public static void Run(JsonElement cases, string root, string id, Func<Request, Audio>? real = null)
    {
        if (real==null) CheckPlayback();
        var dir = Path.Combine(root, "tests", Guid.NewGuid().ToString());
        var seen = new List<Request>();
        bool fail = false;
        var cache = new Cache(dir,id,r =>
        {
            seen.Add(r);
            if (fail) throw new IOException("test");
            return real?.Invoke(r) ?? new Audio(22050, [1,0,2,0]);
        });
        string Output(int n) => Path.Combine(dir,"한글 경로",$"{n}.wav");
        static void Check(bool ok) { if (!ok) throw new Exception("회귀 검사 실패"); }
        try
        {
            foreach (var entry in cases.GetProperty("sequence").EnumerateArray())
            {
                float speed = entry.TryGetProperty("speed", out var s) ? s.GetSingle() : 1;
                var request = new Request(entry.GetProperty("text").GetString()!,speed);
                int before = seen.Count;
                Check(Audio.Valid(cache.Render(request,Output(0))));
                Check(seen.Count-before == entry.GetProperty("engineCalls").GetInt32());
                if (seen.Count != before) Check(seen[^1]==request);
            }
            Check(seen.Count==5);
            var test = new Request("동시 합성 시험입니다.");
            Check(cache.PathFor(test)==cache.PathFor(new(" 동시 합성 시험입니다.\r\n",1)));
            Check(cache.PathFor(test)!=cache.PathFor(test with { Speaker=1 }));
            Check(cache.PathFor(test)!=new Cache(dir,id+"2",_=>throw new Exception()).PathFor(test));
            int initial = seen.Count;
            using var start = new Barrier(10);
            Task.WaitAll(Enumerable.Range(1,10).Select(i => Task.Factory.StartNew(() =>
            {
                start.SignalAndWait();
                Check(Audio.Valid(cache.Render(test,Output(i))));
            },TaskCreationOptions.LongRunning)).ToArray());
            Check(seen.Count==initial+1);
            var bytes = File.ReadAllBytes(cache.PathFor(test));
            bytes[60] ^= 1;
            File.WriteAllBytes(cache.PathFor(test),bytes);
            Check(Audio.Valid(cache.Render(test,Output(11))) && seen.Count==initial+2);
            fail = true;
            var retry = new Request("다시 시도합니다.");
            try { cache.Render(retry,Output(12)); Check(false); }
            catch(IOException e) when(e.Message=="test") { }
            Check(!File.Exists(cache.PathFor(retry)));
            fail = false;
            Check(Audio.Valid(cache.Render(retry,Output(12))) && seen.Count==initial+4);
            using var cancel = new CancellationTokenSource();
            var abort = new Cache(dir, id+"cancel", _ => { cancel.Cancel(); return new Audio(22050,[1,0]); });
            try { abort.Render(test,Output(13),cancel.Token); Check(false); }
            catch(OperationCanceledException) { }
            Check(!File.Exists(abort.PathFor(test)) && !Directory.EnumerateFiles(dir,"*.tmp").Any());
            try { cache.Render(new(new string('가',101)),Output(14)); Check(false); }
            catch(ArgumentException) { }
            if (real==null)
            {
                int generated=0;
                var direct = new Cache(Path.Combine(dir,"cache"),id,_=>{
                    generated++;
                    return new Audio(22050,[1,0,2,0]);
                });
                var raw=direct.RenderWave(test,enabled:false);
                Check(Audio.Valid(raw) && !Directory.Exists(Path.Combine(dir,"cache")));
                var bytes1=direct.RenderWave(test);
                Check(generated==2 && bytes1.SequenceEqual(raw));
                bytes1[44]=0;
                Check(direct.RenderWave(test).SequenceEqual(raw) && generated==2);
                File.WriteAllBytes(direct.PathFor(test),bytes1);
                Check(direct.RenderWave(test).SequenceEqual(raw) && generated==3);
                Check(File.ReadAllBytes(direct.Render(test,Output(17))).SequenceEqual(raw) && generated==3);
                using var canceled=new CancellationTokenSource();
                canceled.Cancel();
                try { direct.RenderWave(test,canceled.Token); Check(false); }
                catch (OperationCanceledException) { }
                Check(generated==3);
                Console.WriteLine("PASS WAV bytes bypass hit corruption recovery isolated playback cancellation");
                string locked=Output(12);
                var retained=File.ReadAllBytes(locked);
                using (File.OpenRead(locked))
                {
                    try { cache.Render(test,locked); Check(false); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                Check(File.ReadAllBytes(locked).SequenceEqual(retained));
                Check(!Directory.EnumerateFiles(dir,"*.tmp",SearchOption.AllDirectories).Any());
                Check(Audio.Valid(cache.Render(test,locked)));
                Console.WriteLine("PASS locked destination preserves original and retries");
                var options = new Preferences { Volume=33, CacheEnabled=false, HttpEnabled=true, Port=19101 };
                options.Save(dir);
                Check(Preferences.Load(dir)==options);
                var bypass = new Request("저장하지 않는 요청입니다.");
                int calls = seen.Count;
                for (int i=0; i<2; i++) Check(Audio.Valid(cache.Render(bypass,Output(15),enabled:false)));
                Check(seen.Count==calls+2 && !File.Exists(cache.PathFor(bypass)));
                byte[] original = File.ReadAllBytes(Output(15));
                byte[] quiet = WaveDevice.Scale(original,0);
                Check(quiet[44]==0 && original[44]==1 && WaveDevice.Scale(original,100).SequenceEqual(original));
                Console.WriteLine("PASS settings roundtrip cache bypass playback volume");
            }
            Console.WriteLine($"PASS {id} sequence=8/5 concurrent=10/1 corruption retry cancel length key");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }
    }
}
