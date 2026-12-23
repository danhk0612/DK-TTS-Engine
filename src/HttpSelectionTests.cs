using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

static class HttpSelectionTests
{
    sealed class Provider : HttpMessageHandler
    {
        internal int Calls;
        internal string Last="";
        internal TaskCompletionSource? Pause;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            using var doc=JsonDocument.Parse(await req.Content!.ReadAsByteArrayAsync(ct));
            Last=doc.RootElement.GetProperty("model_id").GetString()+":"+req.RequestUri!.Segments[^2].TrimEnd('/');
            Interlocked.Increment(ref Calls);
            if (Pause!=null) await Pause.Task.WaitAsync(ct);
            var content=new ByteArrayContent([1,0,2,0]);
            content.Headers.ContentType=new("audio/pcm");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content=content };
        }
    }

    public static void Run()
    {
        var dir=Directory.CreateTempSubdirectory("dk-selection-");
        try { Test(dir.FullName).GetAwaiter().GetResult(); }
        finally { dir.Delete(true); }
    }

    static async Task Test(string root)
    {
        static void Check(bool ok,string label)
        {
            if (!ok) throw new Exception("HTTP selection: "+label);
        }
        var defaults=new Settings("supertonic",2,4);
        var options=new Preferences { CacheEnabled=true,LocalCatalog=true,
            Eleven=new() { ModelId="base",VoiceId="first",HttpPairs="base:more\nextra:other",
                HttpAudio=true,HttpCache=true,HttpPlay=true,HttpStream=true } };
        options.Save(root);
        using var probe=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);
        probe.Start();
        int port=((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var client=new HttpClient(new HttpClientHandler { UseProxy=false }) {
            BaseAddress=new Uri($"http://127.0.0.1:{port}"),Timeout=TimeSpan.FromSeconds(6) };
        string key=new('A',64);
        var provider=new Provider();
        using var upstream=new HttpClient(provider);
        var keys=new ApiKeys(service=>(service==CloudService.ElevenLabs?"fixture":key,1));
        using var playing=new ManualResetEventSlim();
        using var speaker=new Playback((_,token)=>{
            playing.Set();
            token.WaitHandle.WaitOne(10000);
            token.ThrowIfCancellationRequested();
        });
        var cloud=new ElevenHttp(root,speaker,_=>{},keys,upstream,new());
        bool installed=true;
        int renders=0;
        using var server=new HttpTts(port,defaults,root,(m,r,play,token,prefs,verify)=>{
            Check(m.Speaker==r.Speaker && m.Threads==2,"identity");
            verify();
            Interlocked.Increment(ref renders);
            if (play) return null;
            var cache=new Cache(Path.Combine(root,"cache"),m.Name,_=>
                new Audio(24000,[(byte)(m.Speaker+1),(byte)m.Name[0]]));
            return cache.RenderWave(r,token);
        }) { Installed=_=>installed,WindowsVoices=()=>["test A","test B"],Cloud=cloud,Keys=keys };
        server.Begin();
        async Task<byte[]> Send(object body,int expected=200,string path="tts")
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,"/api/"+path) { Content=JsonContent.Create(body) };
            req.Headers.Authorization=new("Bearer",key);
            using var res=await client.SendAsync(req);
            Check((int)res.StatusCode==expected,$"{expected} got {res.StatusCode}");
            return await res.Content.ReadAsByteArrayAsync();
        }
        const string text="시험";
        var first=await Send(new { text });
        Check(first[44]==5,"default");
        var other=await Send(new { text,voice=9 });
        Check(other[44]==10 && other[45]=='s',"speaker override");
        Check((await Send(new { text,engine="ppaso",model="ppaso" }))[45]=='p',"select model");
        Check((await Send(new { text,model="ppaso" }))[44]==1,"different speaker default");
        Check((await Send(new { text,engine="windows",voice="1" }))[45]=='w',"Windows index");
        await Send(new { text,engine="ppaso",voice="0",action="play" },202);
        await Task.WhenAll(Enumerable.Range(0,10).Select(async id=>{
            var result=await Send(new { text,engine="supertonic",voice=id });
            Check(result[44]==id+1,"concurrent speaker isolation");
        }));
        Check((await Send(new { text })).SequenceEqual(first) && server.Settings==defaults,"defaults unchanged");
        int before=renders;
        await Send(new { text,voice=10 },400);
        await Send(new { text,voice=-1 },400);
        await Send(new { text,voice="01" },400);
        await Send(new { text,voice=(string?)null },400);
        await Send(new { text,engine="windows",voice=2 },400);
        await Send(new { text,engine="windows",model="windows" },400);
        await Send(new { text,engine="ppaso",voice=1 },400);
        await Send(new { text,engine="ppaso",model="supertonic" },400);
        await Send(new { text,model="openai" },400);
        installed=false;
        await Send(new { text,engine="ppaso" },503);
        Check(before==renders && provider.Calls==0,"invalid requests rejected");
        server.Update(new(Preferences.CloudEngine,1,0));
        await Send(new { text,engine="windows" },403);
        const string engine="elevenlabs";
        await Send(new { text,engine,voice="other" },403);
        await Send(new { text,engine,model="extra" },403);
        await Send(new { text,engine,voice=1 },400);
        Check(provider.Calls==0,"unauthorized charge");
        await Send(new { text,engine });
        Check(provider.Last=="base:first","cloud default");
        await Send(new { text,engine,voice="more" });
        Check(provider.Last=="base:more","voice only");
        await Send(new { text,engine,model="extra",voice="other" },200,"tts/stream");
        Check(provider.Last=="extra:other","selected cloud pair");
        await Send(new { text,engine,model="extra",voice="other" });
        await Send(new { text,engine });
        Check(provider.Calls==3 && options==Preferences.Load(root),"whole sentence cache and settings");
        using var get=new HttpRequestMessage(HttpMethod.Get,"/api/voices");
        get.Headers.Authorization=new("Bearer",key);
        using var voices=await client.SendAsync(get);
        using var list=JsonDocument.Parse(await voices.Content.ReadAsByteArrayAsync());
        var items=list.RootElement.GetProperty("items");
        Check(items.GetArrayLength()==3 && items[2].GetProperty("models")[0].ValueEquals("extra"),"pair listing");
        provider.Pause=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var running=Send(new { text="대기",engine,model="extra",voice="other" },403);
        Check(SpinWait.SpinUntil(()=>provider.Calls==4,3000),"start");
        var waiting=Send(new { text="대기2",engine,model="extra",voice="other" },403);
        Check(SpinWait.SpinUntil(()=>server.Waiting==1,3000),"queue");
        (options with { Eleven=options.Eleven with { HttpPairs="" } }).Save(root);
        provider.Pause.SetResult();
        await Task.WhenAll(running,waiting);
        await Send(new { text,engine,voice="more" },403);
        Check(provider.Calls==4,"removed pair blocked before cache and provider");
        var active=speaker.Enqueue([1]);
        Check(playing.Wait(1500),"mock speaker start");
        for (int i=0;i<31;i++) _=speaker.Enqueue([2]);
        provider.Pause=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var last=Send(new { text="예약",engine,action="play" },202);
        try
        {
            Check(SpinWait.SpinUntil(()=>provider.Calls==5,3000),"final cloud slot");
            try { _=speaker.Enqueue([3]); throw new Exception("reserved slot taken"); }
            catch (Playback.QueueFullException) { }
        }
        finally { provider.Pause.SetResult(); }
        await last;
        Check(speaker.Queued==32,"reserved handoff");
        await Send(new { text="초과",engine,action="play" },503);
        Check(provider.Calls==5,"full queue invoked provider");
        speaker.Clear();
        speaker.StopCurrent();
        Check(SpinWait.SpinUntil(()=>active.IsCanceled,1000),"mock playback stop");
        Console.WriteLine("PASS paid synthesis reservation, handoff and full queue refusal before provider");
        Console.WriteLine("PASS HTTP local engines, concurrent voices, explicit cloud pairs, defaults, invalid IDs, allowlist, cache and queue revocation");
    }
}
