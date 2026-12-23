using System.Security.Cryptography;
using System.Text.Json;

sealed class Cache(string dir, string engine, Func<Request,Audio> generate, StorageTiming? timing=null, Func<string,Stream>? openTemp=null, bool cloud=false)
{
    readonly string gateName=Retention.GateFor(dir);

    static void Acquire(Mutex gate,CancellationToken token)
    {
        try
        {
            int index=WaitHandle.WaitAny([gate,token.WaitHandle],90000);
            if (index==WaitHandle.WaitTimeout) throw new IOException("캐시 잠금 대기 시간 초과");
            if (index==1) token.ThrowIfCancellationRequested();
        }
        catch (AbandonedMutexException) { }
    }

    public string PathFor(Request request)
    {
        var r = request.Normalize();
        var key = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, engine, lang = "ko", r.Speaker, r.Speed, r.Text });
        return Path.Combine(dir, Convert.ToHexString(SHA256.HashData(key)) + ".wav");
    }
    public string Render(Request input, string output, CancellationToken token = default, bool enabled = true)
    {
        output = Path.GetFullPath(output);
        Resolve(input.Normalize(),output,token,enabled);
        return output;
    }

    public byte[] RenderWave(Request input, CancellationToken token = default, bool enabled = true)
    {
        var request = input.Normalize();
        token.ThrowIfCancellationRequested();
        if (enabled) return Resolve(request,null,token,true);
        var wave = generate(request).ToWave();
        token.ThrowIfCancellationRequested();
        if (!Audio.Valid(wave)) throw new InvalidDataException("WAV 검증 실패");
        return wave;
    }

    internal byte[]? TryReadWave(Request input,CancellationToken token)
    {
        using var gate=new Mutex(false,gateName);
        return TryRead(PathFor(input),gate,Path.GetFileName(dir)=="cache",token);
    }

    // Completed WAVs only need the publication/retention lock. Never wait for
    // synthesis while holding it: the producer needs it to publish its result.
    byte[]? TryRead(string path,Mutex gate,bool managed,CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        Acquire(gate,token);
        try
        {
            token.ThrowIfCancellationRequested();
            timing?.Locked();
            var cached=Audio.ReadValid(path);
            timing?.ReadWave();
            if (cached!=null && managed) Retention.Touch(path,cached.AsSpan(cached.Length-32));
            timing?.Touched();
            return cached;
        }
        finally { gate.ReleaseMutex(); }
    }

    // Only path callers receive an output copy. Playback and HTTP consume
    // exactly the bytes checked while the cache mutex was held.
    byte[] Resolve(Request request, string? output, CancellationToken token, bool enabled)
    {
        string path = enabled ? PathFor(request) : output!;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        bool managed = Path.GetFileName(dir)=="cache";
        bool automatic = output!=null && managed && Retention.ManagedName(output,false) &&
            Path.GetDirectoryName(output)==Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dir))!,"output");
        timing?.Start();
        using var gate = new Mutex(false, gateName);
        if (enabled && TryRead(path,gate,managed,token) is { } cached)
        {
            token.ThrowIfCancellationRequested();
            if (output!=null) WriteCopy(cached,output,token,automatic,gateName,openTemp);
            return cached;
        }
        // Keep the short publication lock shared with cleanup, but never block
        // local generation while a provider is waiting on the network.
        using var producer=new Mutex(false,gateName+(cloud ? "-eleven-synthesis" : "-synthesis"));
        Acquire(producer,token);
        try
        {
            token.ThrowIfCancellationRequested();
            // A concurrent producer may have finished while this request waited.
            var wave=enabled ? TryRead(path,gate,managed,token) : null;
            if (wave==null)
            {
                var temp = path + "." + Guid.NewGuid() + ".tmp";
                try
                {
                    var audio=generate(request);
                    timing?.Start();
                    byte[] digest;
                    using (var file=openTemp?.Invoke(temp) ?? new FileStream(temp,FileMode.CreateNew))
                        digest=audio.WriteTo(file);
                    timing?.Written();
                    // Publish the WAV and its ownership stream in a single rename.
                    if (enabled ? managed : automatic) Retention.Mark(temp,digest,path);
                    timing?.Marked();
                    token.ThrowIfCancellationRequested();
                    wave=Audio.ReadValid(temp);
                    if (wave==null || !wave.AsSpan(wave.Length-32).SequenceEqual(digest))
                        throw new InvalidDataException("WAV 검증 실패");
                    token.ThrowIfCancellationRequested();
                    timing?.Verified();
                    Acquire(gate,token);
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        File.Move(temp, path, true);
                    }
                    finally { gate.ReleaseMutex(); }
                    timing?.Moved();
                }
                finally { File.Delete(temp); }
            }
            if (enabled) token.ThrowIfCancellationRequested();
            if (enabled && output!=null) WriteCopy(wave,output,token,automatic,gateName,openTemp);
            return wave;
        }
        finally { producer.ReleaseMutex(); }
    }

    public static void Copy(string path, string output, CancellationToken token) =>
        WriteCopy(Audio.ReadValid(path) ?? throw new InvalidDataException("반환 파일 오류"),output,token,false);

    static void WriteCopy(byte[] wave, string output, CancellationToken token, bool automatic,
        string gateName=Retention.GateName, Func<string,Stream>? openTemp=null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var copy = output + "." + Guid.NewGuid() + ".tmp";
        try
        {
            // File.Copy would propagate the NTFS ownership stream to caller files.
            using (var target = openTemp?.Invoke(copy) ?? new FileStream(copy,FileMode.CreateNew,FileAccess.Write))
                target.Write(wave);
            if (automatic) Retention.Mark(copy,wave.AsSpan(wave.Length-32),output);
            token.ThrowIfCancellationRequested();
            using var gate = new Mutex(false,gateName);
            Acquire(gate,token);
            try { File.Move(copy, output, true); }
            finally { gate.ReleaseMutex(); }
        }
        finally { File.Delete(copy); }
    }
}
