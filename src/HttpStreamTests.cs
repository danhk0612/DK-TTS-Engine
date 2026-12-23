using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Diagnostics;

sealed partial class Resident
{
    sealed class SplitPcm(byte[] data,Task release) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
        {
            if (Position>=1920) await release.WaitAsync(token);
            int max=Position switch { 0=>1,1=>1919,_=>buffer.Length };
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length,max)],token);
        }
    }

    sealed class StreamProvider : HttpMessageHandler
    {
        internal readonly byte[] Pcm=Enumerable.Range(0,3850).Select(i=>(byte)i).ToArray();
        internal TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
        {
            if (req.Headers.Authorization!=null || req.Headers.GetValues("xi-api-key").Single()!="fixture")
                throw new Exception("stream credential");
            Interlocked.Increment(ref Calls);
            var content=new StreamContent(new SplitPcm(Pcm,Release.Task));
            content.Headers.ContentType=new("audio/pcm");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content=content });
        }
    }

    public static void StreamTests()
    {
        var dir=Directory.CreateTempSubdirectory("dk-stream-");
        try { CheckStream(dir.FullName).GetAwaiter().GetResult(); }
        finally { dir.Delete(true); }
    }

    static async Task CheckStream(string root)
    {
        static void Check(bool ok,string why) { if (!ok) throw new Exception("stream test: "+why); }
        using var probe=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);
        probe.Start();
        int port=((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var stub=new StreamProvider();
        using var provider=new HttpClient(stub);
        using var client=new HttpClient(new SocketsHttpHandler { UseProxy=false,MaxResponseDrainSize=0 }) {
            BaseAddress=new Uri($"http://127.0.0.1:{port}"),Timeout=TimeSpan.FromSeconds(6) };
        string dk=new('A',64),local=new('C',64);
        (string Key,long Stamp)? Keys(CloudService service) => service switch {
            CloudService.DkHttp=>(dk,1),CloudService.DkLocal=>(local,2),CloudService.ElevenLabs=>("fixture",3),_=>null
        };
        var original=new Preferences { CloudOnly=true,CacheEnabled=true,
            Eleven=new ElevenOptions { HttpAudio=true,HttpCache=true,VoiceId="fixture-voice",ModelId="fixture-model" } };
        var prefs=original with { LocalCatalog=true,LocalStatus=true,Eleven=original.Eleven with { HttpStream=true } };
        original.Save(root);
        using var host=new Resident(root,new Playback((_,_)=>throw new Exception("unexpected play")));
        host.StartHttpCore(new Settings(Preferences.CloudEngine,1,0),port,Keys,provider);
        async Task<HttpResponseMessage> Send(string path,int code,string? key,string? text=null,
            string action="audio",string engine="elevenlabs",string fallback="none")
        {
            using var req=new HttpRequestMessage(text==null?HttpMethod.Get:HttpMethod.Post,"/api/"+path);
            if (text!=null) req.Content=JsonContent.Create(new { text,engine,action,fallback });
            if (key!=null) req.Headers.Authorization=new("Bearer",key);
            var res=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead);
            Check((int)res.StatusCode==code,$"{path} expected {code}, got {res.StatusCode}");
            return res;
        }
        const string path="tts/stream";
        using (await Send(path,403,dk,"one")) {}
        using (await Send("models",403,local)) {}
        prefs.Save(root);
        using (await Send(path,401,local,"one")) {}
        using (await Send(path,400,dk,"one","play")) {}
        using (await Send(path,400,dk,"one",engine:"local")) {}
        using (await Send(path,400,dk,"one",fallback:"local")) {}
        using (await Send("voices",401,dk)) {}
        foreach (string route in new[]{"engines","models","voices","health"})
        {
            using var response=await Send(route,200,local);
            using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Check(route=="health"?json.RootElement.GetProperty("status").GetString()=="ok":
                json.RootElement.GetProperty("items").GetArrayLength()==1,route);
        }
        Check(stub.Calls==0,"no unauthorized synthesis");
        Console.WriteLine("PASS GET catalog, health, separate keys and stream permission");
        var watch=Stopwatch.StartNew();
        using (var response=await Send(path,200,dk,"one"))
        {
            Check(response.Headers.TransferEncodingChunked==true &&
                response.Content.Headers.ContentType?.MediaType=="audio/pcm" &&
                response.Headers.GetValues("X-DK-TTS-Format").Single()=="s16le","format");
            using var stream=await response.Content.ReadAsStreamAsync();
            var first=new byte[1920];
            await stream.ReadExactlyAsync(first).AsTask().WaitAsync(TimeSpan.FromSeconds(4));
            Check(first.SequenceEqual(stub.Pcm.Take(1920)) && !stub.Release.Task.IsCompleted,"live data");
            Console.WriteLine($"PASS first 40 ms before provider EOF, loopback {watch.Elapsed.TotalMilliseconds:F2} ms");
            stub.Release.SetResult();
            using var tail=new MemoryStream();
            await stream.CopyToAsync(tail).WaitAsync(TimeSpan.FromSeconds(4));
            Check(tail.ToArray().SequenceEqual(stub.Pcm.Skip(1920)),"tail");
        }
        using (var replay=await Send(path,200,dk,"one"))
            Check((await replay.Content.ReadAsByteArrayAsync()).SequenceEqual(stub.Pcm),"cache PCM");
        using (var wav=await Send("tts",200,dk,"one"))
            Check(Audio.Valid(await wav.Content.ReadAsByteArrayAsync()) && stub.Calls==1,"shared full cache");
        stub.Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var active=await Send(path,200,dk,"two"))
        {
            using var stream=await active.Content.ReadAsStreamAsync();
            await stream.ReadExactlyAsync(new byte[1920]).AsTask().WaitAsync(TimeSpan.FromSeconds(4));
            original.Save(root);
            stub.Release.SetResult();
            try
            {
                int count=await stream.ReadAsync(new byte[4096]).AsTask().WaitAsync(TimeSpan.FromSeconds(4));
                throw new Exception("revoked response ended normally: "+count);
            }
            catch (IOException) {}
        }
        prefs.Save(root);
        using (var restored=await Send(path,200,dk,"two"))
            Check((await restored.Content.ReadAsByteArrayAsync()).SequenceEqual(stub.Pcm) && stub.Calls==3,"no partial cache");
        Check(host.http!.PcmCompleted==3 && host.http.PcmInterrupted==1,"stream counters");
        Console.WriteLine("PASS shared full WAV/PCM cache, tail, midstream revocation, aborted response and recovery");
        stub.Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var active=await Send(path,200,dk,"bad-settings"))
        {
            var stream=await active.Content.ReadAsStreamAsync();
            await stream.ReadExactlyAsync(new byte[1920]).AsTask().WaitAsync(TimeSpan.FromSeconds(4));
            string settingsFile=Path.Combine(root,Preferences.SettingsFile);
            var valid=File.ReadAllBytes(settingsFile);
            try
            {
                File.WriteAllText(settingsFile,"{");
                stub.Release.SetResult();
                try
                {
                    await stream.CopyToAsync(Stream.Null).WaitAsync(TimeSpan.FromSeconds(4));
                    throw new Exception("corrupt settings stream did not abort");
                }
                catch (IOException) { }
                Check(host.lastIssue is {kind:"ip-settings",provider:"elevenlabs",httpStatus:503,partial:true},
                    "settings failure during paid stream");
            }
            finally { File.WriteAllBytes(settingsFile,valid); }
        }
        using (var recovered=await Send(path,200,dk,"one"))
            Check((await recovered.Content.ReadAsByteArrayAsync()).SequenceEqual(stub.Pcm) && stub.Calls==4,
                "no automatic retry after settings failure");
        var only=prefs with { Eleven=prefs.Eleven with { HttpAudio=false } };
        only.Save(root);
        using (await Send("tts",403,dk,"one")) {}
        stub.Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var disconnected=await Send(path,200,dk,"three"))
        {
            var first=await disconnected.Content.ReadAsStreamAsync();
            await first.ReadExactlyAsync(new byte[1920]).AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        }
        stub.Release.SetResult();
        using (var next=await Send(path,200,dk,"one"))
            Check((await next.Content.ReadAsByteArrayAsync()).SequenceEqual(stub.Pcm),"recovery after disconnect");
        stub.Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stalled=await Send(path,200,dk,"four");
        var listener=host.http;
        host.http=null;
        await Task.Run(listener.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Check(!stub.Release.Task.IsCompleted && stub.Calls==6,"shutdown while provider stalled");
        Console.WriteLine("PASS stream-only permission, client disconnect recovery, shutdown while receiving");
    }
}
