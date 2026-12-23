using System.Net.Http.Json;

internal static class ElevenSpeech
{
    internal static readonly HttpClient Client=new(new HttpClientHandler { AllowAutoRedirect=false,UseCookies=false });

    // Do not expose an incomplete WAV or overwrite a file selected by another process.
    internal static void SaveWave(Audio audio,string path)
    {
        string temp=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,$".dk-{Guid.NewGuid():N}.tmp");
        var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        try
        {
            using (stream) audio.WriteTo(stream);
            File.Move(temp,path,false);
        }
        catch { File.Delete(temp); throw; }
    }

    internal static Task<Audio> PreviewAsync(ElevenOptions settings,string text,CancellationToken token,
        Func<IPcmOutput>? open=null,Action? started=null,Action<Audio>? received=null)
    {
        token.ThrowIfCancellationRequested();
        string key=ServiceKeyStore.Read(CloudService.ElevenLabs) ?? throw new InvalidOperationException();
        return open==null ? GenerateAsync(Client,key,settings,text,token,Preferences.Root,null) :
            PcmPlayback.RunAsync(open,(push,ct)=>GenerateAsync(Client,key,settings,text,ct,Preferences.Root,push),
                token,started,received);
    }

    internal static async Task<Audio> GenerateAsync(HttpClient client,string key,ElevenOptions settings,
        string text,CancellationToken token,string root,Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask>? push,
        Action? beforeSend=null)
    {
        settings.Validate();
        if (!settings.Ready || !ServiceKeyStore.IsValid(key)) throw new InvalidOperationException();
        string sentence=new Request(text).Normalize().Text;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var request=new HttpRequestMessage(HttpMethod.Post,
            $"https://api.elevenlabs.io/v1/text-to-speech/{settings.VoiceId}/stream?output_format=pcm_24000");
        request.Headers.Add("xi-api-key",key);
        request.Content=JsonContent.Create(new {
            text=sentence,model_id=settings.ModelId,
            voice_settings=new { speed=settings.Speed,stability=settings.Stability,similarity_boost=settings.Similarity }
        });
        ElevenBudget.Reserve(root,settings,sentence.Length,timeout.Token);
        // A concurrent settings save may have revoked access while the budget lock was held.
        beforeSend?.Invoke();
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode!=System.Net.HttpStatusCode.OK ||
            response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is not
            ("audio/pcm" or "audio/x-pcm" or "application/octet-stream"))
            throw new InvalidDataException();
        using var stream=await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await ElevenPcm.ReadAsync(stream,response.Content.Headers.ContentLength,timeout.Token,push).ConfigureAwait(false);
    }
}
