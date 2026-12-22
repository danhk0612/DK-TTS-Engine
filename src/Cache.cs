using System.Security.Cryptography;
using System.Text.Json;

record Request(string Text, float Speed = 1, int Speaker = 0)
{
    public Request Normalize()
    {
        string s = Text.ReplaceLineEndings("\n").Trim();
        if (s.Length is < 1 or > 100 || !s.Any(char.IsLetterOrDigit) || s.Any(c => char.IsControl(c) && c != '\n'))
            throw new ArgumentException("문자 또는 숫자를 포함한 1~100자만 지원합니다.");
        if (!(Speed >= 0.5f && Speed <= 2) || Speaker < 0) throw new ArgumentException("속도 또는 화자 오류");
        return this with { Text = s };
    }
}

record Audio(int Rate, byte[] Pcm)
{
    public double Seconds => Pcm.Length / (2d * Rate);
    public void Write(string path)
    {
        using var stream = new FileStream(path, FileMode.CreateNew);
        WriteTo(stream);
    }

    public byte[] ToWave()
    {
        using var stream = new MemoryStream(Pcm.Length+84);
        WriteTo(stream);
        return stream.ToArray();
    }

    internal byte[] WriteTo(Stream stream)
    {
        using var w = new BinaryWriter(stream,System.Text.Encoding.UTF8,leaveOpen:true);
        w.Write("RIFF"u8); w.Write(Pcm.Length + 76); w.Write("WAVEfmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate);
        w.Write(Rate*2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(Pcm.Length); w.Write(Pcm);
        w.Write("hash"u8); w.Write(32); w.Flush();
        w.BaseStream.Position = 0;
        byte[] digest=SHA256.HashData(w.BaseStream);
        w.Write(digest);
        w.Flush();
        return digest;
    }

    public static bool Valid(string path) => ReadValid(path)!=null;

    public static byte[]? ReadValid(string path)
    {
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        return Valid(bytes) ? bytes : null;
    }

    public static bool Valid(byte[] bytes)
    {
        return bytes.Length > 84 && bytes.Length % 2 == 0 &&
            BitConverter.ToInt32(bytes,4) == bytes.Length-8 &&
            BitConverter.ToInt32(bytes,24) is >= 8000 and <= 96000 &&
            BitConverter.ToInt32(bytes,40) == bytes.Length-84 &&
            bytes.AsSpan(44,bytes.Length-84).ContainsAnyExcept((byte)0) &&
            SHA256.HashData(bytes.AsSpan(0,bytes.Length-32)).AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length-32));
    }
}

sealed class Cache(string dir, string engine, Func<Request,Audio> generate, StorageTiming? timing=null, Func<string,Stream>? openTemp=null)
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
        using var producer=new Mutex(false,gateName+"-synthesis");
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
