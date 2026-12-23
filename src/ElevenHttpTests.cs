using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

sealed partial class Resident
{
    sealed class SpeechStub : HttpMessageHandler
    {
        internal int Calls;
        internal volatile bool Hold;
        internal string? LastText;
        internal decimal Speed;
        internal HttpStatusCode Status=HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if (request.Method!=HttpMethod.Post || request.Headers.Authorization!=null ||
                request.Headers.GetValues("xi-api-key").Single()!="fixture" ||
                request.RequestUri!.Host!="api.elevenlabs.io") throw new Exception("Provider request");
            using var body=JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            LastText=body.RootElement.GetProperty("text").GetString();
            Speed=body.RootElement.GetProperty("voice_settings").GetProperty("speed").GetDecimal();
            Interlocked.Increment(ref Calls);
            while (Hold) await Task.Delay(5,token);
            var pcm=new ByteArrayContent([1,0,2,0]);
            pcm.Headers.ContentType=new("audio/pcm");
            return new HttpResponseMessage(Status) { Content=pcm,ReasonPhrase="fixture" };
        }
    }

    public static void CloudTests()
    {
        var folder=Directory.CreateTempSubdirectory("dk-cloud-tests-");
        try { CheckCloud(folder.FullName).GetAwaiter().GetResult(); }
        finally { folder.Delete(true); }
    }

    static async Task CheckCloud(string dir)
    {
        static void Check(bool ok,string label)
        {
            if (!ok) throw new Exception("Cloud test: "+label);
        }
        static void Wait(Func<bool> predicate) => Check(SpinWait.SpinUntil(predicate,5000),"deadline");
        using var probe=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);
        probe.Start();
        int port=((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var stub=new SpeechStub();
        using var provider=new HttpClient(stub);
        using var client=new HttpClient(new HttpClientHandler { UseProxy=false }) {
            BaseAddress=new Uri($"http://127.0.0.1:{port}"),Timeout=TimeSpan.FromSeconds(10) };
        var played=new System.Collections.Concurrent.ConcurrentQueue<int>();
        using var resume=new ManualResetEventSlim(true);
        using var host=new Resident(dir,new Playback((wave,token)=>{
            played.Enqueue(BitConverter.ToInt32(wave,24));
            if (!resume.Wait(5000,token)) throw new TimeoutException();
        }));
        var local=new Settings("ppaso",2,0);
        host.current=local;
        host.engine=new Engine("local-fixture",new PpasoWorker(()=>throw new Exception("Unexpected worker"),host.health));
        var cache=new Cache(Path.Combine(dir,"cache"),host.engine.Id,_=>new Audio(22050,[1,0]));
        byte[] expected=cache.RenderWave(new Request("local"));
        string dk=new('A',64);
        string localKey=new('C',64);
        long localRevision=5,dkRevision=1,providerRevision=2;
        int keyReads=0;
        (string,long) LocalCredential()
        {
            long revision=Volatile.Read(ref localRevision);
            Interlocked.Increment(ref keyReads);
            return (localKey,revision);
        }
        (string Key,long Stamp)? Keys(CloudService service) => service switch {
            CloudService.DkLocal when localRevision!=0 => LocalCredential(),
            CloudService.DkHttp when dkRevision!=0 => (dk,Volatile.Read(ref dkRevision)),
            CloudService.ElevenLabs when providerRevision!=0 => ("fixture",Volatile.Read(ref providerRevision)),
            _=>null
        };
        var server=host.http=host.CreateListener(local,port,Keys,provider);
        server.Begin();
        var settings=new ElevenOptions { ModelId="sample",VoiceId="voice",Speed=1.15m };
        void Save(ElevenOptions options,bool enabled=true,string dictionary="DK=디케이") =>
            new Preferences { Eleven=options,CacheEnabled=enabled,Pronunciations=dictionary }.Save(dir);
        async Task<byte[]> Post(string text,int status=200,string action="audio",string? key="valid",float? speed=null)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,"/api/tts");
            if (text=="local") req.Content=JsonContent.Create(new {text,action});
            else if (text=="explicit local") req.Content=JsonContent.Create(new {text,action,engine="local"});
            else req.Content=JsonContent.Create(new {text,action,speed,engine="elevenlabs"});
            if (key!=null) req.Headers.Authorization=new("Bearer",key=="valid" ? dk : key);
            using var response=await client.SendAsync(req);
            byte[] bytes=await response.Content.ReadAsByteArrayAsync();
            Check((int)response.StatusCode==status,$"status {(int)response.StatusCode} expected {status}");
            if (status==200) Check(Audio.Valid(bytes),"wave");
            else
            {
                string json=System.Text.Encoding.UTF8.GetString(bytes);
                Check(!json.Contains("fixture") && !json.Contains(dk) && !json.Contains(localKey),"error privacy");
                using var reply=JsonDocument.Parse(bytes);
                Check(reply.RootElement.GetProperty("accepted").GetBoolean()==(status==202),"response");
            }
            return bytes;
        }

        Save(settings);
        Check((await Post("local",key:null)).SequenceEqual(expected),"local default");
        await Post("DK",403);
        settings=settings with { HttpAudio=true,HttpCache=true };
        Save(settings);
        await Post("DK",401,key:null);
        await Post("DK",401,key:new string('B',64));
        await Post("DK",403,"play");
        await Post("DK",400,speed:1.21f);
        await Post("DK",400,speed:1.001f);
        var original=Preferences.Load(dir);
        var blocked=original with { IpRules="allow\ton\t127.0.0.0/8\ndeny\ton\t127.0.0.1" };
        blocked.Save(dir,original);
        await Post("local",403,key:null);
        await Post("DK",403);
        Check(server.IpDenied==2 && server.IpAllowed>0 && server.IpHistory.Length is >0 and <=8,"live IP block");
        original.Save(dir,blocked);
        async Task Status(int code,string? key=null)
        {
            using var req=new HttpRequestMessage(HttpMethod.Get,"/api/status");
            if (key!=null) req.Headers.Authorization=new("Bearer",key);
            using var response=await client.SendAsync(req);
            Check((int)response.StatusCode==code && response.Content.Headers.ContentType?.MediaType=="application/json","status reply");
            if (code==401) Check(response.Headers.WwwAuthenticate.Single().Scheme=="Bearer","auth challenge");
            if (code!=200) return;
            using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Check(json.RootElement.EnumerateObject().Select(x=>x.Name).SequenceEqual(
                new[]{"version","cloudOnly","engine","waiting"}),"minimal status fields");
        }
        await Status(403);
        using (var wrong=await client.PostAsJsonAsync("/api/status",new {}))
            Check(wrong.StatusCode==HttpStatusCode.MethodNotAllowed && wrong.Content.Headers.Allow.SequenceEqual(new[]{"GET"}),"status method");
        var secured=original with { LocalAudio="key",LocalPlay="deny",LocalStatus=true };
        Check(secured.OnlyServicesChanged(original),"save without voice restart");
        secured.Save(dir,original);
        await Status(401);
        await Status(401,dk);
        await Status(200,localKey);
        await Post("local",401,key:null);
        await Post("local",401,key:dk);
        await Post("DK",401,key:localKey);
        await Post("local",403,"play",localKey);
        Check((await Post("local",key:localKey)).SequenceEqual(expected),"authorized cached WAV");
        localRevision=0;
        await Post("local",503,key:localKey);
        localRevision=6;
        var playOnly=secured with { LocalAudio="deny",LocalPlay="key" };
        playOnly.Save(dir,secured);
        await Post("local",403,key:localKey);
        await Post("local",401,"play",null);
        Task<byte[]> inProgress,queuedLocal;
        lock (host.synthesis)
        {
            int beforeReads=keyReads;
            inProgress=Post("local",401,"play",localKey);
            Wait(()=>Volatile.Read(ref keyReads)>=beforeReads+2);
            queuedLocal=Post("local",401,"play",localKey);
            Wait(()=>server.Waiting==1);
            Interlocked.Increment(ref localRevision);
        }
        await Task.WhenAll(inProgress,queuedLocal);
        Check(played.IsEmpty,"rotation before playback");
        lock (host.synthesis)
        {
            int startReads=keyReads;
            inProgress=Post("local",403,"play",localKey);
            Wait(()=>Volatile.Read(ref keyReads)>=startReads+2);
            secured.Save(dir,playOnly);
        }
        await inProgress;
        Check(played.IsEmpty,"revoked local playback");
        File.WriteAllText(Path.Combine(dir,Preferences.SettingsFile),"{\"LocalAudio\":\"invalid\"}");
        await Post("local",503,key:null);
        _=Preferences.Load(dir);
        await Post("local",503,key:null);
        original.Save(dir);
        Console.WriteLine("PASS separate local key, status, blocked actions, rotation while waiting, corrupt settings recovery");
        Check(stub.Calls==0,"no unauthorized sends");
        var first=await Post("DK");
        Check(stub.Calls==1 && stub.LastText=="디케이" && stub.Speed==1.15m && BitConverter.ToInt32(first,24)==24000,"dictionary");
        blocked.Save(dir,original);
        await Post("DK",403);
        original.Save(dir,blocked);
        Check((await Post("DK")).SequenceEqual(first) && stub.Calls==1,"cache");
        Console.WriteLine("PASS IP rules live, local and cloud before provider and cache, restore without restart");
        await Post("DK",401,key:null);
        Save(settings with { HttpAudio=false,HttpPlay=true });
        await Post("DK",403);
        await Post("DK",202,"play");
        var cloudPlay=Preferences.Load(dir);
        (cloudPlay with { LocalPlay="key" }).Save(dir);
        await Post("local",202,"play",localKey);
        cloudPlay.Save(dir);
        Wait(()=>played.Count==2);
        Check(played.SequenceEqual(new[]{24000,22050}) && stub.Calls==1 && host.current==local,"play queue and local identity");
        Console.WriteLine("PASS cloud HTTP default deny, separate audio/play, bearer checks before cache, dictionary and shared FIFO");
        Save(settings);
        await Post("DK",speed:0.9f);
        Check(stub.Speed==0.9m,"speed override");
        await Post("DK");
        Check(stub.Calls==2,"speed cache isolation");
        providerRevision++;
        await Post("DK");
        Save(settings with { Stability=0.25m });
        await Post("DK");
        Save(settings,dictionary:"DK=디케");
        await Post("DK");
        Check(stub.Calls==5 && stub.LastText=="디케","provider/options/dictionary cache isolation");
        Save(settings with { HttpCache=false });
        await Post("DK");
        await Post("DK");
        Save(settings,false);
        await Post("DK");
        Check(stub.Calls==8,"both cache switches");
        Console.WriteLine("PASS cloud full sentence cache, revision, pronunciation, speed and stability isolation");

        settings=settings with { HttpCache=false };
        Save(settings);
        stub.Hold=true;
        var lead=Post("busy");
        Wait(()=>stub.Calls==9);
        var copies=Enumerable.Range(0,5).Select(_=>Post("busy")).ToArray();
        Wait(()=>server.Joined==5);
        await Post("overload",503);
        Check((await Post("local",key:null)).SequenceEqual(expected),"local while cloud stalled");
        stub.Hold=false;
        await Task.WhenAll(copies.Append(lead));
        Check(stub.Calls==9,"single in-flight request");
        Check(server.IpHistory.Length==8,"bounded history");
        stub.Hold=true;
        var active=Post("active",403);
        Wait(()=>stub.Calls==10);
        var pending=Post("pending",403);
        Wait(()=>server.Waiting==1);
        Save(settings with { HttpAudio=false });
        stub.Hold=false;
        await Task.WhenAll(active,pending);
        Check(stub.Calls==10,"revoked while queued");
        Save(settings);
        stub.Hold=true;
        active=Post("rotating",401);
        Wait(()=>stub.Calls==11);
        dkRevision++;
        stub.Hold=false;
        await active;
        dkRevision=0;
        await Post("missing",503);
        dkRevision=3;
        stub.Status=HttpStatusCode.Unauthorized;
        await Post("provider",502);
        Check(host.lastIssue is {kind:"provider-auth",provider:"elevenlabs",httpStatus:502},"provider key diagnostic");
        stub.Status=HttpStatusCode.TooManyRequests;
        await Post("limited",429);
        Check(host.lastIssue?.kind=="provider-limit","provider limit diagnostic");
        stub.Status=HttpStatusCode.OK;
        Save(settings with { DayLimit=1 });
        await Post("limit",429);
        Check(host.lastIssue?.kind=="budget-limit","local limit diagnostic");
        string ledger=Path.Combine(dir,"eleven-attempts.json");
        byte[] previous=File.ReadAllBytes(ledger);
        File.WriteAllText(ledger,"{");
        await Post("unreadable",503);
        Check(File.ReadAllText(ledger)=="{","ledger preserved");
        File.WriteAllBytes(ledger,previous);
        Check(stub.Calls==13,"no retries or over-budget requests");
        Save(settings);
        await Post("recovered");
        Check(stub.Calls==14 && !host.Status().Contains("fixture") && !host.Status().Contains(dk),"recovery and status");
        Console.WriteLine("PASS cloud duplicate join, local responsiveness, permission revocation, rotation, budget, errors and recovery");
        Save(settings with { HttpPlay=true });
        resume.Reset();
        try
        {
            var playing=host.playback.Enqueue(expected);
            Wait(()=>played.Count==3);
            for (int n=0;n<32;n++) _=host.playback.Enqueue(expected);
            await Post("overflow",503,"play");
            Check(stub.Calls==14 && host.playback.Queued==32,"queue full checked before billing");
            host.playback.Clear();
            resume.Set();
            await playing;
        }
        finally { resume.Set(); }
        async Task Fallback(string engine,string fallback,int code,string action="audio",bool used=false)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,"/api/tts");
            req.Content=JsonContent.Create(new { text="local",engine,fallback,action,speed=0.70 });
            req.Headers.Authorization=new("Bearer",dk);
            using var res=await client.SendAsync(req);
            Check((int)res.StatusCode==code,"fallback HTTP status "+(int)res.StatusCode);
            Check(res.Headers.TryGetValues("X-DK-TTS-Fallback",out var names)==used &&
                (!used || names!.Single()=="ppaso"),"fallback response header");
            if (used && code==200)
            {
                var bytes=await res.Content.ReadAsByteArrayAsync();
                Check(bytes.SequenceEqual(expected),"fallback must use local voice/speed");
            }
        }
        var beforePolicy=Preferences.Load(dir);
        (beforePolicy with { LocalAudio="key",LocalPlay="deny" }).Save(dir);
        await Fallback("elevenlabs","local",403);
        await Fallback("elevenlabs","local",403,"play");
        beforePolicy.Save(dir);
        await Fallback("local","elevenlabs",400);
        await Fallback("elevenlabs","invalid",400);
        stub.Status=HttpStatusCode.ServiceUnavailable;
        await Fallback("elevenlabs","none",502);
        await Fallback("elevenlabs","local",200,used:true);
        Check(host.lastIssue is {fallback:true,kind:"provider-network",provider:"elevenlabs",httpStatus:null},"local recovery diagnostic");
        using (var snapshot=JsonDocument.Parse(host.Status()))
        {
            var issues=snapshot.RootElement.GetProperty("recentIssues");
            Check(issues.GetArrayLength()==8 && issues[0].GetProperty("fallback").GetBoolean() &&
                !issues[1].GetProperty("fallback").GetBoolean(),"bounded diagnostic history");
        }
        int before=host.playback.Played;
        await Fallback("elevenlabs","local",202,"play",true);
        Wait(()=>host.playback.Played==before+1);
        stub.Status=HttpStatusCode.Unauthorized;
        await Fallback("elevenlabs","local",502);
        stub.Status=HttpStatusCode.TooManyRequests;
        await Fallback("elevenlabs","local",429);
        stub.Status=HttpStatusCode.OK;
        await Fallback("elevenlabs","local",200);
        Check(stub.Calls==20 && server.Fallbacks==2,"fallback counts, no extra provider calls");
        Console.WriteLine("PASS explicit one-way fallback, WAV and play, local speed, response header, no retry on authentication or quota errors");

        host.StartHttpCore(new Settings(Preferences.CloudEngine,1,0),port,Keys,provider);
        await Fallback("elevenlabs","local",403);
        Check(host.http==server && host.current==local && server.Settings.CloudOnly,"live switch without replacing local voice");
        await Post("local",403,key:null);
        stub.Hold=true;
        async Task Interrupted(string sentence)
        {
            using var responseBody=JsonContent.Create(new { engine="elevenlabs",text=sentence });
            using var req=new HttpRequestMessage(HttpMethod.Post,"/api/tts"){ Content=responseBody };
            req.Headers.Authorization=new("Bearer",dk);
            try
            {
                using var response=await client.SendAsync(req);
                Check(!response.IsSuccessStatusCode || response.Content.Headers.ContentLength==0,"shutdown returned audio");
            }
            catch (HttpRequestException) { }
        }
        var waiting=Interrupted("shutdown");
        Wait(()=>stub.Calls==21);
        var queued=Interrupted("pending shutdown");
        Wait(()=>server.Waiting==1);
        host.http=null;
        await Task.Run(server.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(waiting,queued);
        Check(stub.Calls==21,"queued request sent on shutdown");
        Console.WriteLine("PASS cloud playback overflow before billing and HTTP shutdown cancels active and pending work");

        stub.Hold=false;
        var cloudOnly=new Settings(Preferences.CloudEngine,1,0);
        var speaker=new Playback((wave,_)=>played.Enqueue(BitConverter.ToInt32(wave,24))) { ReservationRoot=dir };
        using var clean=new Resident(dir,speaker);
        var saved=new Preferences { CloudOnly=true,HttpEnabled=true,Port=port,
            Eleven=settings with { HttpAudio=true,HttpPlay=true } };
        saved.Save(dir);
        clean.StartHttpCore(cloudOnly,port,Keys,provider);
        clean.StartHttpCore(cloudOnly,port,Keys,provider);
        using (var state=JsonDocument.Parse(clean.Status()))
        {
            Check(state.RootElement.GetProperty("httpCloudOnly").GetBoolean() &&
                state.RootElement.GetProperty("engine").ValueKind==JsonValueKind.Null &&
                state.RootElement.GetProperty("httpSpeaker").ValueKind==JsonValueKind.Null,"cloud-only status");
        }
        await Post("local",403,key:null);
        await Post("explicit local",403);
        await Post("local",403,"play");
        await Post("no key",401,key:null);
        using (WaveDevice.Reserve(true,dir))
        {
            await Post("speaker busy",503,"play");
            Check(stub.Calls==21,"rejected before billing");
            await Post("audio during preview");
        }
        await Post("speaker ready",202,"play");
        Wait(()=>speaker.Played==1);
        Check(clean.engine==null && clean.current==null && clean.loads==0 && stub.Calls==23,"no local synthesis");
        var listener=clean.http!;
        try { clean.StartHttpCore(new Settings("invalid",1,0),port,Keys,provider); throw new Exception("invalid switch"); }
        catch (ArgumentException) { }
        Check(clean.http==listener && listener.Settings.CloudOnly,"failed switch changed listener");
        await Post("local",403,key:null);
        clean.http=null;
        listener.Dispose();
        var loaded=Preferences.Load(dir);
        clean.StartHttpCore(new Settings(loaded.EngineFor("http"),loaded.Threads,loaded.Speaker),loaded.Port,Keys,provider);
        await Post("after restart");
        Check(clean.engine==null && stub.Calls==24,"cloud-only restart");
        stub.Hold=true;
        active=Post("IP active",403);
        Wait(()=>stub.Calls==25);
        pending=Post("IP queued",403);
        Wait(()=>clean.http!.Waiting==1);
        (loaded with { IpRules=blocked.IpRules }).Save(dir,loaded);
        stub.Hold=false;
        await Task.WhenAll(active,pending);
        Check(stub.Calls==25,"blocked queued provider call");
        loaded.Save(dir);
        await Post("IP recovered");
        (loaded with { LocalStatus=true }).Save(dir);
        await Status(200,localKey);
        loaded.Save(dir);
        Check(stub.Calls==26,"IP unblock");
        (loaded with { HttpPerMinute=1 }).Save(dir,loaded);
        await Post("one");
        using (var limited=await client.PostAsJsonAsync("/api/tts",new {text="two"}))
            Check((int)limited.StatusCode==429 && limited.Headers.RetryAfter?.Delta?.TotalSeconds is >0 and <=60 &&
                clean.http!.Rate.Limited==1 && stub.Calls==27,"rate and Retry-After");
        loaded.Save(dir);
        await Post("three");
        Check(stub.Calls==28,"live rate limit recovery");
        Console.WriteLine("PASS shared HTTP limit, Retry-After and live recovery");
        Console.WriteLine("PASS IP change during cloud request, pending call blocked and recovery");
        Console.WriteLine("PASS cloud-only cold start, default and explicit local denied, speaker busy before billing, WAV, play and restart");
    }
}
