using System.Diagnostics;

sealed class StorageTiming
{
    readonly Stopwatch clock=new();
    double write, verify, move, mark, wait, readWave, touch;
    public void Locked() => wait=Lap();
    public void ReadWave() => readWave=Lap();
    public void Touched() => touch=Lap();
    double Lap()
    {
        double ms=clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        return ms;
    }
    public void Start() => clock.Restart();
    public void Written() => write=Lap();
    public void Verified() => verify=Lap();
    public void Moved() => move=Lap();
    public void Marked() => mark=Lap();

    public static void Run(CancellationToken token)
    {
        // One real utterance reused as the generator fixture to isolate storage costs.
        using var engine=new Engine("ppaso",2,0);
        var audio=engine.Generate(new Request("대기번호 125번 고객님, 3번 창구로 이동해 주십시오."));
        byte[] original=audio.ToWave();
        var temp=Directory.CreateTempSubdirectory("dk-storage-");
        try
        {
            var timing=new StorageTiming();
            int calls=0;
            var cache=new Cache(Path.Combine(temp.FullName,"cache"),engine.Id,
                _=>{ calls++; return audio; },timing);
            Console.WriteLine("round,bytes,writeMs,verifyMs,moveMs,markMs,missMs,hitMs,copyMs,lockMs,readVerifyMs,touchMs");
            for (int i=-4;i<=60;i++)
            {
                var request=new Request($"번호 {i}");
                int before=calls;
                var elapsed=Stopwatch.StartNew();
                byte[] wave=cache.RenderWave(request,token);
                double miss=elapsed.Elapsed.TotalMilliseconds;
                elapsed.Restart();
                byte[] hit=cache.RenderWave(request,token);
                double read=elapsed.Elapsed.TotalMilliseconds;
                var hitParts=(timing.wait,timing.readWave,timing.touch);
                string target=Path.Combine(temp.FullName,"output",Guid.NewGuid()+".wav");
                elapsed.Restart();
                cache.Render(request,target,token);
                double copy=elapsed.Elapsed.TotalMilliseconds;
                if (calls!=before+1 || !original.AsSpan().SequenceEqual(wave) ||
                    !original.AsSpan().SequenceEqual(hit) || !original.AsSpan().SequenceEqual(File.ReadAllBytes(target)))
                    throw new InvalidDataException("WAV 저장 회귀 검사 실패");
                if (i>0) Console.WriteLine($"{i},{wave.Length},{timing.write:F4},{timing.verify:F4},{timing.move:F4},{timing.mark:F4},{miss:F4},{read:F4},{copy:F4},{hitParts.wait:F4},{hitParts.readWave:F4},{hitParts.touch:F4}");
            }
        }
        finally { temp.Delete(true); }
    }
}
