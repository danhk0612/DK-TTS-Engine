internal static class ElevenPcm
{
    public const int SampleRate=24000;
    public const int MaxBytes=SampleRate*2*120;

    // Raw mono PCM16 has no end marker. For an unknown length the HTTP stream
    // must surface transport failures. Only the completed Audio may be cached.
    internal static async Task<Audio> ReadAsync(Stream stream,long? contentLength,CancellationToken token,
        Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask>? onChunk=null)
    {
        token.ThrowIfCancellationRequested();
        if (contentLength is long length && (length<=0 || length>MaxBytes || length%2!=0))
            throw new InvalidDataException("ElevenLabs PCM 응답 길이가 올바르지 않습니다.");

        int limit=(int)(contentLength ?? MaxBytes);
        using var pcm=new MemoryStream();
        byte[] buffer=new byte[8192];
        int received=0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int read=await stream.ReadAsync(buffer.AsMemory(0,Math.Min(buffer.Length,limit-received+1)),token)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (read==0) break;
            if (read>limit-received) throw new InvalidDataException("ElevenLabs PCM 응답 길이를 초과했습니다.");

            // A chunk may end halfway through a sample. Include its first byte
            // in the next callback, without emitting it twice.
            int start=received & ~1;
            pcm.Write(buffer,0,read);
            received+=read;
            int complete=(received & ~1)-start;
            if (onChunk!=null && complete>0)
                await onChunk(pcm.GetBuffer().AsMemory(start,complete),token).ConfigureAwait(false);
        }
        if (received==0 || received%2!=0 || (contentLength!=null && received!=limit))
            throw new InvalidDataException("ElevenLabs PCM 응답이 비어 있거나 잘렸습니다.");
        if (!pcm.GetBuffer().AsSpan(0,received).ContainsAnyExcept((byte)0))
            throw new InvalidDataException("ElevenLabs PCM 응답이 무음입니다.");
        return new Audio(SampleRate,pcm.ToArray());
    }
}
