using System.Net;

// A partial response belongs only to this caller. The cache publishes the validated sentence.
internal sealed class HttpPcm(HttpListenerResponse response,Action firstBlock)
{
    internal sealed class DeliveryException() : IOException("PCM 전송이 중단됐습니다.");
    const int Frame=ElevenPcm.SampleRate*2/25; // 40 ms
    readonly byte[] buffer=new byte[Frame];
    int buffered,sent;

    internal async ValueTask Receive(ReadOnlyMemory<byte> pcm,Action check,CancellationToken token)
    {
        while (!pcm.IsEmpty)
        {
            int count=Math.Min(Frame-buffered,pcm.Length);
            pcm[..count].CopyTo(buffer.AsMemory(buffered));
            buffered+=count;
            pcm=pcm[count..];
            if (buffered==Frame)
            {
                await Write(buffer,check,token).ConfigureAwait(false);
                buffered=0;
            }
        }
    }

    internal async Task Complete(byte[] wave,Action check,CancellationToken token)
    {
        // Both cache hits and the unsent tail come from a validated DK WAV.
        if (!Audio.Valid(wave) || BitConverter.ToInt32(wave,24)!=ElevenPcm.SampleRate)
            throw new InvalidDataException("PCM 형식을 확인하세요.");
        int bytes=BitConverter.ToInt32(wave,40);
        if (sent+buffered>bytes) throw new InvalidDataException("PCM 길이 오류");
        while (sent<bytes)
            await Write(wave.AsMemory(44+sent,Math.Min(bytes-sent,8192)),check,token).ConfigureAwait(false);
    }

    async ValueTask Write(ReadOnlyMemory<byte> data,Action check,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        check();
        if (sent==0)
        {
            response.StatusCode=200;
            response.ContentType="audio/pcm; rate=24000; channels=1";
            response.Headers["X-DK-TTS-Format"]="s16le";
            response.SendChunked=true;
        }
        try
        {
            await response.OutputStream.WriteAsync(data,token).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10),token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpListenerException or IOException or TimeoutException or ObjectDisposedException)
        {
            token.ThrowIfCancellationRequested();
            throw new DeliveryException();
        }
        if (sent==0) firstBlock();
        sent+=data.Length;
    }
}
