using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

sealed partial class Resident
{
    public static void OpenAiTests()
    {
        var dir=Directory.CreateTempSubdirectory("dk-realtime-");
        try { CheckRealtime(dir.FullName).GetAwaiter().GetResult(); }
        finally { dir.Delete(true); }
    }

    static async Task CheckRealtime(string root)
    {
        static void Check(bool value,string label)
        {
            if (!value) throw new Exception("Realtime fixture: "+label);
        }
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct=timeout.Token;
        using var probe=new TcpListener(IPAddress.Loopback,0);
        probe.Start();
        int port=((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var ws=new TcpListener(IPAddress.Loopback,0);
        ws.Start();
        byte[] pcm=Enumerable.Range(0,3850).Select(i=>(byte)i).ToArray();
        int calls=0,played=0;
        string mode="live",voice="marin";
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks=new List<Task>();
        async Task ServeFixture()
        {
            using var transport=await ws.AcceptTcpClientAsync(ct);
            using var socket=WebSocket.CreateFromStream(transport.GetStream(),true,null,TimeSpan.Zero);
            async Task Send(object input)
            {
                byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(input);
                await socket.SendAsync(bytes.AsMemory(0,3),WebSocketMessageType.Text,false,ct);
                await socket.SendAsync(bytes.AsMemory(3),WebSocketMessageType.Text,true,ct);
            }
            async Task<JsonElement> Read(string type)
            {
                byte[] bytes=new byte[8192];
                int n=0;
                while (true)
                {
                    var part=await socket.ReceiveAsync(bytes.AsMemory(n),ct);
                    n+=part.Count;
                    if (part.EndOfMessage) break;
                }
                var e=JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0,n));
                Check(e.GetProperty("type").GetString()==type,"event order");
                return e;
            }
            await Send(new { type="session.created" });
            var session=(await Read("session.update")).GetProperty("session");
            var output=session.GetProperty("audio").GetProperty("output");
            Check(output.GetProperty("voice").GetString()==voice && output.GetProperty("speed").GetDecimal()==1.15m &&
                output.GetProperty("format").GetProperty("rate").GetInt32()==24000,"voice and speed");
            await Send(new { type="session.updated" });
            var item=(await Read("conversation.item.create")).GetProperty("item");
            Check(item.GetProperty("content")[0].GetProperty("text").GetString()=="디케이","pronunciation");
            await Read("response.create");
            if (mode=="model_not_found" || mode=="invalid_api_key")
            {
                await Send(new { type="error",error=new { code=mode,message="private fixture" } });
                return;
            }
            if (mode=="limit")
            {
                await Send(new { type="error",error=new { code="rate_limit_exceeded" } });
                return;
            }
            await Send(new { type="response.created",response=new { id="test" } });
            if (mode=="failed")
            {
                await Send(new { type="response.done",response=new { id="test",status="failed",
                    status_details=new { error=new { code="insufficient_quota" } } } });
                return;
            }
            Task Delta(int start,int length) => Send(new { type="response.output_audio.delta",response_id="test",
                delta=Convert.ToBase64String(pcm,start,length) });
            await Delta(0,1);
            await Delta(1,1919);
            if (mode=="cancel") return;
            if (mode=="live") await release.Task.WaitAsync(ct);
            await Delta(1920,pcm.Length-1920);
            await Send(new { type="response.output_audio.done",response_id="test" });
            await Send(new { type="response.done",response=new { id="test",status=mode=="short"?"incomplete":"completed",usage=new { input_tokens=12,output_tokens=25,total_tokens=37 } } });
        }
        async Task<WebSocket> Connect(string model,string key,CancellationToken token)
        {
            Check(model=="gpt-realtime-2.1-mini" && key=="fixture-ai","model/provider key");
            Interlocked.Increment(ref calls);
            tasks.Add(ServeFixture());
            var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp) { NoDelay=true };
            await socket.ConnectAsync(ws.LocalEndpoint,token);
            return WebSocket.CreateFromStream(new NetworkStream(socket,true),false,null,TimeSpan.Zero);
        }
        string dk=new('A',64);
        long stamp=3;
        (string Key,long Stamp)? Keys(CloudService service) => service switch {
            CloudService.DkHttp=>(dk,1),CloudService.DkLocal=>(new string('B',64),2),
            CloudService.OpenAI=>("fixture-ai",stamp),CloudService.ElevenLabs=>("fixture",3),_=>null
        };
        var other=new SpeechStub();
        using var provider=new HttpClient(other);
        using var client=new HttpClient(new HttpClientHandler { UseProxy=false }) {
            BaseAddress=new Uri($"http://127.0.0.1:{port}"), Timeout=TimeSpan.FromSeconds(5) };
        var options=new Preferences { CloudOnly=true,LocalCatalog=true,CacheEnabled=true,Pronunciations="DK=디케이" };
        options.Save(root);
        var ai=options.OpenAi with { HttpAudio=true,HttpPlay=true,HttpStream=true,HttpCache=true,Speed=1.15m };
        using var host=new Resident(root,new Playback((_,_)=>Interlocked.Increment(ref played)));
        host.http=host.CreateListener(new(Preferences.CloudEngine,1,0),port,Keys,provider,Connect);
        host.http.Begin();
        async Task<byte[]> Post(int status,string engine="openai",string action="audio",bool auth=true)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,"/api/tts") { Content=JsonContent.Create(new { text="DK",engine,action }) };
            if (auth) req.Headers.Authorization=new("Bearer",dk);
            using var res=await client.SendAsync(req,ct);
            Check((int)res.StatusCode==status,"expected "+status+" got "+res.StatusCode);
            return await res.Content.ReadAsByteArrayAsync(ct);
        }
        await Post(403);
        options=options with { OpenAi=ai,Eleven=ai with { ModelId="fixture-model" } };
        options.Save(root);
        await Post(401,auth:false);
        Check(calls==0,"unauthorized send");
        using (var req=new HttpRequestMessage(HttpMethod.Post,"/api/tts/stream") {
            Content=JsonContent.Create(new { text="DK",engine="openai" }) })
        {
            req.Headers.Authorization=new("Bearer",dk);
            using var res=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
            Check(res.IsSuccessStatusCode,"stream");
            using var stream=await res.Content.ReadAsStreamAsync(ct);
            var block=new byte[1920];
            await stream.ReadExactlyAsync(block,ct);
            Check(block.SequenceEqual(pcm.Take(1920)) && !release.Task.IsCompleted,"first audio");
            release.SetResult();
            using var tail=new MemoryStream();
            await stream.CopyToAsync(tail,ct);
            Check(tail.ToArray().SequenceEqual(pcm.Skip(1920)),"tail");
        }
        var wav=await Post(200);
        Check(Audio.Valid(wav) && wav.AsSpan(44,pcm.Length).SequenceEqual(pcm),"WAV cache");
        await Post(202,action:"play");
        Check(SpinWait.SpinUntil(()=>played==1,2000) && calls==1,"play");
        var date=DateOnly.FromDateTime(DateTime.Now);
        Check(ElevenBudget.Read(OpenAiSpeech.BudgetRoot(root),date).Day==3 && ElevenBudget.Read(root,date).Day==0,"ledger");
        string tokenRoot=OpenAiSpeech.BudgetRoot(root);
        Check(OpenAiTotals.Read(tokenRoot,date)==new OpenAiTotals(date,12,25,1,0),"reported once on cache hit");
        Check(OpenAiTotals.Read(tokenRoot,date.AddMonths(1)).Reported==0,"token month reset");
        var second=await Post(200,"elevenlabs");
        Check(!wav.SequenceEqual(second) && other.Calls==1,"provider cache namespace");
        foreach (string path in new[]{"engines","voices","models"})
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,"/api/"+path);
            request.Headers.Authorization=new("Bearer",new string('B',64));
            using var res=await client.SendAsync(request,ct);
            using var json=JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync(ct));
            Check(json.RootElement.GetProperty("items").GetArrayLength()==2,"catalog");
        }
        voice="cedar";
        ai=ai with { VoiceId=voice,DayLimit=3 };
        (options with { OpenAi=ai }).Save(root);
        await Post(429);
        Check(calls==1,"limit before connect");
        Check(host.lastIssue is {provider:"openai",kind:"budget-limit",httpStatus:429},"OpenAI limit diagnostic");
        ai=ai with { DayLimit=0 };
        (options with { OpenAi=ai }).Save(root);
        mode="short";
        await Post(502);
        mode="limit";
        await Post(429);
        mode="normal";
        await Post(200);
        stamp++;
        await Post(200);
        Check(OpenAiTotals.Read(tokenRoot,date)==new OpenAiTotals(date,36,75,3,0),"only completed responses");
        using (var missing=JsonDocument.Parse("{\"usage\":{\"input_tokens\":5}}"))
            OpenAiTotals.Record(tokenRoot,missing.RootElement,date);
        Check(OpenAiTotals.Read(tokenRoot,date)==new OpenAiTotals(date,36,75,3,1),"partial usage");
        Check(calls==5 && host.http.Cloud!.OpenAiCalls==3,"no retry, incomplete not cached, account change");
        mode="cancel";
        using var canceled=new CancellationTokenSource();
        int delivered=0;
        try
        {
            await OpenAiSpeech.GenerateAsync("fixture-ai",ai,"디케이",canceled.Token,root,(block,_)=>{
                delivered+=block.Length;
                canceled.Cancel();
                return ValueTask.CompletedTask;
            },()=>{},Connect);
            throw new Exception("expected cancellation");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) {}
        Check(delivered==1920,"cancel during first frame");
        (options with { OpenAi=ai with { HttpAudio=false } }).Save(root);
        await Post(403);
        Check(calls==6,"revoked cache permission");
        var enabled=options with { OpenAi=ai with { HttpPairs="gpt-realtime-2.1-mini:marin" } };
        enabled.Save(root);
        voice="marin";
        mode="normal";
        async Task Override(string model,int expected)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,"/api/tts/stream") {
                Content=JsonContent.Create(new { text="DK",engine="openai",model,voice }) };
            req.Headers.Authorization=new("Bearer",dk);
            using var result=await client.SendAsync(req,ct);
            Check((int)result.StatusCode==expected,"OpenAI model selection");
            if (expected==200) Check((await result.Content.ReadAsByteArrayAsync(ct)).SequenceEqual(pcm),"selected voice PCM");
        }
        await Override("gpt-realtime-2.1",403);
        using (var reported=JsonDocument.Parse("{\"usage\":{\"input_tokens\":1,\"output_tokens\":1,\"total_tokens\":2}}"))
            Parallel.For(0,8,_=>OpenAiTotals.Record(tokenRoot,reported.RootElement,date));
        Check(OpenAiTotals.Read(tokenRoot,date)==new OpenAiTotals(date,44,83,11,1),"concurrent token updates");
        string statistics=Path.Combine(tokenRoot,"response-tokens.json");
        File.WriteAllText(statistics,"{");
        await Override(ai.ModelId,200);
        Check(File.ReadAllText(statistics)=="{","token error preserves audio and damaged statistics");
        Check(calls==7 && Preferences.Load(root)==enabled,"OpenAI default unchanged");
        foreach (var (scenario,status) in new[]{("model_not_found",404),("invalid_api_key",401),("failed",429)})
        {
            voice=ai.VoiceId;
            mode=scenario;
            int before=calls;
            try
            {
                await OpenAiSpeech.GenerateAsync("fixture-ai",ai,"디케이",ct,root,null,()=>{},Connect);
                throw new Exception("unexpected success "+mode);
            }
            catch (HttpRequestException e)
            {
                Check((int?)e.StatusCode==status && !e.Message.Contains("private fixture"),scenario);
            }
            Check(calls==before+1,"no provider retry");
        }
        await Task.WhenAll(tasks);
        Console.WriteLine("PASS OpenAI loopback WebSocket events, first PCM before EOF, WAV/play cache, separate auth, lookup, budget, incomplete, quota and rotation");
    }
}
