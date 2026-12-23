internal static class ElevenPcmTests
{
    sealed class Chunks(byte[] bytes,int chunkSize,bool fail=false,bool stall=false) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
        {
            if (Position==Length)
            {
                if (fail) throw new IOException("simulated disconnect");
                if (stall) return WaitForCancellation(token);
            }
            return base.ReadAsync(buffer[..Math.Min(buffer.Length,chunkSize)],token);
        }

        static async ValueTask<int> WaitForCancellation(CancellationToken token)
        {
            await Task.Delay(2000,token).ConfigureAwait(false);
            throw new Exception("PCM 읽기 취소 시간 초과");
        }
    }

    public static void Run() => Verify().GetAwaiter().GetResult();

    static async Task Verify()
    {
        static async Task Reject<T>(Task<Audio> response) where T : Exception
        {
            try { await response.ConfigureAwait(false); }
            catch (T) { return; }
            throw new Exception($"Expected {typeof(T).Name}");
        }

        byte[] sample=[0,1,2,3,4,5,6,7,8,9];
        foreach (int chunk in new[]{1,2,3,9,10})
        {
            using var source=new Chunks(sample,chunk);
            using var delivered=new MemoryStream();
            var audio=await ElevenPcm.ReadAsync(source,chunk%2==0 ? sample.Length : null,default,(part,_)=>{
                if (part.IsEmpty || part.Length%2!=0 || (delivered.Length==0 && chunk<9 && source.Position>=sample.Length))
                    throw new Exception("PCM 청크 정렬 또는 전달 시점 오류");
                delivered.Write(part.Span);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
            if (audio.Rate!=24000 || !audio.Pcm.SequenceEqual(sample) ||
                !delivered.ToArray().SequenceEqual(sample) || !Audio.Valid(audio.ToWave()))
                throw new Exception("PCM 또는 WAV 변환 오류");
        }
        foreach (long length in new long[]{-1,0,3,8,12,ElevenPcm.MaxBytes+2})
            await Reject<InvalidDataException>(ElevenPcm.ReadAsync(new Chunks(sample,3),length,default));
        byte[] oversized=new byte[ElevenPcm.MaxBytes+2];
        oversized[0]=1;
        foreach (byte[] invalid in new[]{Array.Empty<byte>(),sample[..9],new byte[8],oversized})
            await Reject<InvalidDataException>(ElevenPcm.ReadAsync(new Chunks(invalid,8192),null,default));
        await Reject<IOException>(ElevenPcm.ReadAsync(new Chunks(sample,2,fail:true),null,default));
        using var canceled=new CancellationTokenSource();
        using var interrupted=new Chunks(sample,2);
        await Reject<OperationCanceledException>(ElevenPcm.ReadAsync(interrupted,null,canceled.Token,(_,_)=>{
            canceled.Cancel();
            return ValueTask.CompletedTask;
        }));
        if (interrupted.Position!=2) throw new Exception("PCM 취소 후 추가 읽기");
        using var waiting=new CancellationTokenSource();
        var pending=ElevenPcm.ReadAsync(new Chunks(sample,2,stall:true),null,waiting.Token);
        waiting.Cancel();
        await Reject<OperationCanceledException>(pending).ConfigureAwait(false);
        Console.WriteLine("PASS ElevenLabs PCM16 chunks, WAV integrity, limits, truncation, silence, disconnect and cancellation");
    }
}
