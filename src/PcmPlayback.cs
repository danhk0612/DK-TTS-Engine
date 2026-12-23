using System.Threading.Channels;

interface IPcmOutput : IDisposable
{
    ValueTask WriteAsync(ReadOnlyMemory<byte> pcm,CancellationToken token);
    ValueTask DrainAsync(CancellationToken token);
}

static class PcmPlayback
{
    internal const int BlockSize=ElevenPcm.SampleRate*2*40/1000;
    internal delegate Task<Audio> Receive(Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> push,
        CancellationToken token);

    // The receiver times out independently of playback. Bound the queue by the
    // same 120 s ceiling as ElevenPcm, including when the source is very fast.
    internal static async Task<Audio> RunAsync(Func<IPcmOutput> open,Receive receive,CancellationToken token,
        Action? started=null,Action<Audio>? received=null)
    {
        token.ThrowIfCancellationRequested();
        using var session=CancellationTokenSource.CreateLinkedTokenSource(token);
        var queue=Channel.CreateBounded<byte[]>(new BoundedChannelOptions(ElevenPcm.MaxBytes/BlockSize)
            { SingleReader=true,SingleWriter=true });
        var output=open(); // Reject a missing device before starting a billable request.
        var playing=Consume();
        var receiving=Produce();
        await Task.WhenAll(receiving,playing).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await receiving.ConfigureAwait(false);

        async Task Consume()
        {
            try
            {
                using (output)
                {
                    bool first=true;
                    await foreach (byte[] chunk in queue.Reader.ReadAllAsync(session.Token).ConfigureAwait(false))
                    {
                        session.Token.ThrowIfCancellationRequested();
                        await output.WriteAsync(chunk,session.Token).ConfigureAwait(false);
                        if (first) { first=false; started?.Invoke(); }
                    }
                    session.Token.ThrowIfCancellationRequested();
                    await output.DrainAsync(session.Token).ConfigureAwait(false);
                }
            }
            catch { session.Cancel(); throw; }
        }

        async Task<Audio> Produce()
        {
            byte[] block=new byte[BlockSize];
            int used=0,total=0;
            ValueTask Push(ReadOnlyMemory<byte> pcm,CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                session.Token.ThrowIfCancellationRequested();
                if (pcm.Length%2!=0 || pcm.Length>ElevenPcm.MaxBytes-total)
                    throw new InvalidDataException("PCM 길이 오류");
                total+=pcm.Length;
                while (!pcm.IsEmpty)
                {
                    int take=Math.Min(pcm.Length,BlockSize-used);
                    pcm[..take].CopyTo(block.AsMemory(used));
                    used+=take;
                    pcm=pcm[take..];
                    if (used==BlockSize)
                    {
                        if (!queue.Writer.TryWrite(block)) throw new InvalidDataException("재생 대기 한도 초과");
                        block=new byte[BlockSize];
                        used=0;
                    }
                }
                return ValueTask.CompletedTask;
            }

            try
            {
                var audio=await receive(Push,session.Token).ConfigureAwait(false);
                session.Token.ThrowIfCancellationRequested();
                if (total==0 || total!=audio.Pcm.Length || audio.Rate!=ElevenPcm.SampleRate)
                    throw new InvalidDataException("PCM 수신 오류");
                if (used>0 && !queue.Writer.TryWrite(block[..used]))
                    throw new InvalidDataException("재생 대기 한도 초과");
                // A completed sentence remains reusable if the device fails while draining.
                received?.Invoke(audio);
                return audio;
            }
            catch { session.Cancel(); throw; }
            finally { queue.Writer.TryComplete(); }
        }
    }
}
