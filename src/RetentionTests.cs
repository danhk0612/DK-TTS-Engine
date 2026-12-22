static class RetentionTests
{
    static void CheckIsolation(string root)
    {
        using var started=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        var audio=new Audio(22050,[1,0]);
        var input=new Request("독립 캐시");
        int calls=0;
        var busy=new Cache(Path.Combine(root,"one","cache"),"test",_=>{
            Interlocked.Increment(ref calls);
            started.Set();
            if (!release.Wait(3000)) throw new TimeoutException();
            return audio;
        });
        var other=new Cache(Path.Combine(root,"two","cache"),"test",_=>audio);
        var expected=other.RenderWave(input);
        var warm=new Request("이미 합성한 문장");
        var seed=new Cache(Path.Combine(root,"one","cache"),"test",_=>audio);
        seed.RenderWave(warm);
        var first=Task.Run(()=>busy.RenderWave(input));
        if (!started.Wait(2000)) throw new TimeoutException();
        var same=Task.Run(()=>busy.RenderWave(input));
        var hit=Task.Run(()=>other.Render(input,Path.Combine(root,"two","copy.wav")));
        var cached=Task.Run(()=>busy.RenderWave(warm));
        bool independent;
        try { independent=Task.WaitAll([hit,cached],1000); }
        finally { release.Set(); }
        Task.WaitAll(first,same,hit,cached);
        if (!independent || calls!=1 || !cached.Result.SequenceEqual(expected) || !File.ReadAllBytes(hit.Result).SequenceEqual(expected))
            throw new Exception($"캐시 루트 격리 실패 independent={independent} calls={calls}");
        Console.WriteLine("PASS concurrent warm hit, independent cache roots, same key single synthesis");
    }

    public static void Run()
    {
        string root = Directory.CreateTempSubdirectory("DK-TTS-Retention-").FullName;
        try
        {
            CheckIsolation(root);
            Check(Retention.GateFor(Path.Combine(Preferences.Root,"CACHE","."))==Retention.GateName,"legacy gate");
            Check(Retention.GateFor(Path.Combine(root,"cache"))==Retention.GateFor(Path.Combine(root,"CACHE",".")),"normalized gate");
            var options = new Preferences { AutoCleanup=true, CacheLimitMiB=1, CacheDays=30, OutputHours=24 };
            static void Check(bool valid, string label)
            {
                if (!valid) throw new Exception("Retention: "+label);
            }
            string Output() => Path.Combine(root,"output",Guid.NewGuid()+".wav");
            var pcm = new byte[600000];
            pcm[0] = 1;
            var audio = new Audio(22050,pcm);
            var cache = new Cache(Path.Combine(root,"cache"),"fake",_=>audio);
            var a = new Request("A");
            var b = new Request("B");
            string auto = cache.Render(a,Output());
            string other = cache.Render(b,Output());
            string legacy = cache.PathFor(new Request("C"));
            audio.Write(legacy);
            string explicitCopy = cache.Render(b,Output());
            Cache.Copy(auto,explicitCopy,default);
            var now = DateTime.UtcNow;
            foreach (string path in new[] {auto,legacy,explicitCopy})
                File.SetLastWriteTimeUtc(path,now.AddDays(-60));
            File.SetLastWriteTimeUtc(cache.PathFor(a),now.AddDays(-3));
            File.SetLastWriteTimeUtc(cache.PathFor(b),now.AddDays(-2));
            cache.Render(a,Output()); // Refresh A to make B the least recently used.
            Retention.Sweep(root,options with { AutoCleanup=false });
            Check(File.Exists(auto) && File.Exists(cache.PathFor(b)),"disabled");
            using (File.OpenRead(auto))
            {
                Retention.Sweep(root,options);
                Check(File.Exists(auto),"open file");
            }
            Check(!File.Exists(cache.PathFor(b)) && File.Exists(cache.PathFor(a)),"LRU");
            File.SetLastWriteTimeUtc(cache.PathFor(a),now.AddDays(-60));
            string bypass = cache.Render(a,Output(),enabled:false);
            File.SetLastWriteTimeUtc(bypass,now.AddDays(-60));
            Retention.Sweep(root,options);
            Check(!File.Exists(auto) && !File.Exists(bypass) && !File.Exists(cache.PathFor(a)),"expiry and retry");
            Check(File.Exists(legacy) && File.Exists(explicitCopy) && File.Exists(other),"legacy explicit fresh");
            cache.Render(a,Output());
            using (File.OpenRead(cache.PathFor(a))) Check(Retention.ClearCache(root)==0,"clear locked");
            Check(Retention.ClearCache(root)==1 && File.Exists(legacy) && File.Exists(explicitCopy) && File.Exists(other),"clear managed only");
            Console.WriteLine("PASS retention opt-in LRU expiry locked retry legacy explicit");
        }
        finally { Directory.Delete(root,true); }
    }
}
