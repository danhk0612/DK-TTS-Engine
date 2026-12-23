using System.Security.Cryptography;
using System.Text;

sealed class CloudFailure(int status,string message,string kind="cloud") : Exception(message)
{
    internal int Status { get; }=status;
    internal string Kind { get; }=kind;
    internal bool Transient { get; init; }
}

internal sealed class ApiKeys(Func<CloudService,(string Key,long Stamp)?> read)
{
    internal (string Key,long Stamp) Credential(CloudService service)
    {
        try
        {
            if (read(service) is { } entry && entry.Stamp>0) return entry;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidDataException) { }
        throw new CloudFailure(503,"서버의 접근 키 설정을 확인하세요.",service==CloudService.DkLocal?"local-key":"cloud");
    }

    internal long Authenticate(string? header,CloudService service)
    {
        string kind=service==CloudService.DkLocal?"local-key":"cloud";
        const string prefix="Bearer ";
        if (header==null || header.Length!=prefix.Length+64 || !header.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
            throw new CloudFailure(401,"접근 키가 필요합니다.",kind);
        var dk=Credential(service);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(header[prefix.Length..]),Encoding.UTF8.GetBytes(dk.Key)))
            throw new CloudFailure(401,"접근 키를 확인하세요.",kind);
        return dk.Stamp;
    }
}

// The HTTP queue carries credential revision timestamps only. Never persist or
// forward a caller's DK bearer token to the provider.
sealed class ElevenHttp(string root,Playback playback,Action<Task> observe,
    ApiKeys keys,HttpClient client,HttpsOptions endpoint,OpenAiSpeech.Connect? connect=null)
{
    internal sealed record Grant(long Access,long Provider,System.Net.IPAddress Peer,CloudService Service,string Model,string Voice,bool Stream=false,Settings? Fallback=null);
    int calls,hits,openAiCalls;
    internal int OpenAiCalls => Volatile.Read(ref openAiCalls);
    internal int Calls => Volatile.Read(ref calls);
    internal int Hits => Volatile.Read(ref hits);

    static void RequirePermission(ElevenOptions settings,bool play,bool stream)
    {
        if (!(stream ? settings.HttpStream : play ? settings.HttpPlay : settings.HttpAudio))
            throw new CloudFailure(403,"이 클라우드 작업은 허용되지 않습니다.");
    }

    internal Grant Authorize(string? header,bool play,ElevenOptions settings,System.Net.IPAddress peer,CloudService service,bool stream,string? model,string? voice)
    {
        RequirePermission(settings,play,stream);
        long access=keys.Authenticate(header,CloudService.DkHttp);
        if (!settings.Ready) throw new CloudFailure(503,"서버에서 모델과 화자를 선택하세요.");
        model??=settings.ModelId;
        voice??=settings.VoiceId;
        if (!settings.Allows(model,voice)) throw new CloudFailure(403,"허용된 모델과 화자 조합을 선택하세요.","voice-policy");
        return new(access,keys.Credential(service).Stamp,peer,service,model,voice,stream);
    }

    string Recheck(Grant grant,bool play,bool cache)
    {
        var latest=Preferences.HttpSettings(root,endpoint);
        if (!IpPolicy.Parse(latest.IpRules).Allows(grant.Peer))
            throw new CloudFailure(403,"IP 접근 정책에 따라 차단됐습니다.","ip-denied");
        var selected=grant.Service==CloudService.OpenAI ? latest.OpenAi : latest.Eleven;
        RequirePermission(selected,play,grant.Stream);
        if (!selected.Allows(grant.Model,grant.Voice))
            throw new CloudFailure(403,"모델과 화자 조합의 허용이 해제됐습니다.","voice-policy");
        if (cache && !(latest.CacheEnabled && selected.HttpCache))
            throw new CloudFailure(403,"캐시 권한이 변경됐습니다. 다시 요청하세요.");
        if (keys.Credential(CloudService.DkHttp).Stamp!=grant.Access)
            throw new CloudFailure(401,"DK 접근 키가 변경됐습니다.");
        var provider=keys.Credential(grant.Service);
        if (provider.Stamp!=grant.Provider || !selected.Ready)
            throw new CloudFailure(403,"서비스 연결이 변경됐습니다. 다시 요청하세요.");
        return provider.Key;
    }

    internal void CheckFallback(Grant grant,bool play) => Recheck(grant,play,false);

    internal byte[]? Render(Grant grant,Request input,bool play,Preferences options,CancellationToken token,HttpPcm? stream=null)
    {
        token.ThrowIfCancellationRequested();
        bool openAi=grant.Service==CloudService.OpenAI;
        var settings=(openAi ? options.OpenAi : options.Eleven) with { ModelId=grant.Model,VoiceId=grant.Voice,Speed=decimal.Round((decimal)input.Speed,2) };
        bool enabled=options.CacheEnabled && settings.HttpCache;
        Recheck(grant,play,enabled);
        void CheckStream() => Recheck(grant,false,enabled);
        using var reservation=play ? playback.CheckAvailable(options) : null;
        var spoken=options.ApplyDictionary(input.Text);
        string id=System.Text.Json.JsonSerializer.Serialize(new {
            provider=openAi ? "openai/realtime/pcm_24000/v1" : "elevenlabs/stream/pcm_24000/v1",grant.Provider,settings.ModelId,settings.VoiceId,
            stability=(int)(settings.Stability*100),similarity=(int)(settings.Similarity*100),spoken
        });
        Audio? received=null;
        var cache=new Cache(Path.Combine(root,"cache"),id,_=>{
            token.ThrowIfCancellationRequested();
            string key=Recheck(grant,play,enabled);
            try
            {
                Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask>? push=
                    stream==null ? null : (pcm,ct)=>stream.Receive(pcm,CheckStream,ct);
                void CheckSend() => Recheck(grant,play,enabled);
                var audio=(openAi ? OpenAiSpeech.GenerateAsync(key,settings,spoken,token,root,push,CheckSend,connect)
                    : ElevenSpeech.GenerateAsync(client,key,settings,spoken,token,root,push,CheckSend)).GetAwaiter().GetResult();
                if (openAi) Interlocked.Increment(ref openAiCalls);
                Interlocked.Increment(ref calls);
                Recheck(grant,play,enabled);
                return received=audio;
            }
            catch (Preferences.HttpSettingsException) { throw; }
            catch (HttpPcm.DeliveryException) { throw; }
            catch (BudgetException ex)
            {
                throw ex.Exceeded ? new CloudFailure(429,ex.Message,"budget-limit")
                    : new CloudFailure(503,"전송량 기록, 저장된 설정과 PC 날짜를 확인하세요.","budget-record");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new CloudFailure(504,"클라우드 응답 시간이 초과됐습니다.","provider-timeout") { Transient=true }; }
            catch (HttpRequestException ex) when (ex.StatusCode==System.Net.HttpStatusCode.TooManyRequests)
            { throw new CloudFailure(429,"클라우드 요청 또는 사용량 한도를 확인하세요.","provider-limit"); }
            catch (HttpRequestException ex) when ((int?)ex.StatusCode is >=500 and <=599 ||
                ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ResponseEnded)
            { throw new CloudFailure(502,"클라우드 서비스와 통신할 수 없습니다.","provider-network") { Transient=true }; }
            catch (HttpRequestException ex) when (ex.StatusCode==System.Net.HttpStatusCode.NotFound)
            { throw new CloudFailure(502,"공급자 모델·화자와 사용 권한을 확인하세요.","provider-response"); }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            { throw new CloudFailure(502,"공급자 API 키와 합성 권한을 확인하세요.","provider-auth"); }
            catch (Exception ex) when (openAi && ex is System.Net.WebSockets.WebSocketException or
                System.Text.Json.JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
            { throw new CloudFailure(502,"OpenAI Realtime 연결 또는 응답을 확인하세요.","provider-realtime"); }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException)
            { throw new CloudFailure(502,"클라우드 합성 실패 · 연결과 서비스 설정을 확인하세요.","provider-response"); }
        },cloud:true);
        byte[] wave;
        try { wave=cache.RenderWave(input,token,enabled); }
        catch (Exception ex) when (received!=null && ex is IOException or UnauthorizedAccessException)
        {
            // Do not repeat a paid call when only the local cache write failed.
            wave=received.ToWave();
        }
        token.ThrowIfCancellationRequested();
        Recheck(grant,play,enabled);
        if (received==null) Interlocked.Increment(ref hits);
        if (stream!=null)
        {
            stream.Complete(wave,CheckStream,token).GetAwaiter().GetResult();
            return null;
        }
        if (!play) return wave;
        observe(reservation!.Enqueue(wave));
        return null;
    }
}
