using System.Diagnostics;
using System.Speech.Synthesis;
using System.Speech.AudioFormat;
using SherpaOnnx;
using System.Security.Cryptography;

interface ISpeechProvider : IDisposable
{
    string Id { get; }
    Audio Generate(Request request, CancellationToken token);
    Process? Worker => null;
    void Prepare(CancellationToken token=default) { }
}

sealed class Engine : IDisposable
{
    readonly ISpeechProvider provider;
    public readonly string Id;
    public int Calls;
    public Process? Worker => provider.Worker;
    public void Prepare(CancellationToken token=default) => provider.Prepare(token);

    internal Engine(string id, PpasoWorker worker)
    {
        Id=id;
        provider=new PpasoProvider(id,worker);
    }

    public Engine(string name, int threads, int speaker, WorkerHealth? health=null, CancellationToken token=default, string? probe=null)
    {
        if (!Preferences.Engines.Contains(name)) throw new ArgumentException("이 패키지에 포함되지 않은 엔진입니다.");
        if (threads is < 1 or > 2) throw new ArgumentException("스레드 오류");
        string folder=probe ?? (Preferences.Edition=="Download" && EngineSpec.For(name).RequiresModel
            ? Preferences.ActiveFolder(name) ?? throw new IOException("모델 관리에서 먼저 다운로드하세요.")
            : Environment.CurrentDirectory);
        provider=name switch {
            "ppaso" => new PpasoProvider(folder,threads,speaker,health,token),
            "windows" => new WindowsProvider(speaker),
            "supertonic" => new SupertonicProvider(folder,threads,speaker),
            _ => throw new ArgumentException("엔진 또는 스레드 오류")
        };
        Id=provider.Id;
    }

    public Audio Generate(Request r) => Generate(r,default);

    internal Audio Generate(Request r,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Calls++;
        return provider.Generate(r,token);
    }

    public void Dispose() => provider.Dispose();
}

sealed class PpasoProvider : ISpeechProvider
{
    readonly PpasoWorker worker;
    public string Id { get; }
    public Process? Worker => worker.Child;
    public void Prepare(CancellationToken token=default) => worker.Prepare(token);

    internal PpasoProvider(string id,PpasoWorker worker)
    {
        Id=id;
        this.worker=worker;
    }

    public PpasoProvider(string folder,int threads,int speaker,WorkerHealth? health,CancellationToken token)
    {
        if (speaker != 0) throw new ArgumentException("Ppaso는 화자 0만 지원합니다.");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var line in File.ReadLines(Path.Combine(folder,"ppaso/model.sha256")))
        {
            var fields = line.Split("  ", 2);
            using var file = File.OpenRead(Path.Combine(folder,"ppaso/local/model", fields[1]));
            var actual = SHA256.HashData(file);
            if (Convert.ToHexString(actual) != fields[0]) throw new InvalidDataException("Ppaso 자산 불일치");
            digest.AppendData(actual);
        }
        foreach (string file in new[] {"ppaso/worker.py","ppaso/reading.py","ppaso/requirements.txt"})
            digest.AppendData(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder,file))));
        string source=Preferences.Edition=="Download" ? "download" : "53d09664";
        Id = $"ppaso/{source}/{threads}/{Convert.ToHexString(digest.GetHashAndReset())}";
        worker = new PpasoWorker(() => PpasoWorker.Start(threads,folder), health ?? new());
        try { worker.Prepare(token); }
        catch { worker.Dispose(); throw; }
    }

    public Audio Generate(Request r,CancellationToken token)
    {
        if (!EngineSpec.For("ppaso").AcceptsSpeed(r.Speed)) throw new ArgumentException("Ppaso 속도는 0.80~1.20배입니다.");
        return new(22050, worker.Generate(r.Text,r.Speed,token));
    }

    public void Dispose() => worker.Dispose();
}

sealed class WindowsProvider : ISpeechProvider
{
    readonly SpeechSynthesizer speech;
    public string Id { get; }

    public WindowsProvider(int speaker)
    {
        speech = new();
        try
        {
            var voice = speech.GetInstalledVoices().Where(v => v.Enabled && v.VoiceInfo.Culture.Name == "ko-KR")
                .Select(v => v.VoiceInfo).ElementAtOrDefault(speaker) ?? throw new ArgumentException("한국어 음성 없음");
            speech.SelectVoice(voice.Name);
            Id = $"System.Speech/10.0.16/{Environment.OSVersion.Version}/{voice.Id}/{voice.Name}";
        }
        catch { speech.Dispose(); throw; }
    }

    public Audio Generate(Request r,CancellationToken token)
    {
        using var stream = new MemoryStream();
        speech.Rate = (int)Math.Round(Math.Log2(r.Speed) * 10);
        speech.SetOutputToAudioStream(stream, new SpeechAudioFormatInfo(22050, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        try { speech.Speak(r.Text); }
        finally { speech.SetOutputToNull(); }
        return new(22050, stream.ToArray());
    }

    public void Dispose() => speech.Dispose();
}

sealed class SupertonicProvider : ISpeechProvider
{
    readonly OfflineTts neural;
    public string Id { get; }

    public SupertonicProvider(string folder,int threads,int speaker)
    {
        // Keep the installation path out of native file names, including non-ASCII user folders.
        // Both the dedicated probe and the resident process start in the app directory.
        string modelDirectory=Path.Combine(folder,"model");
        if (Preferences.Edition=="Download")
            modelDirectory=Path.GetRelativePath(Environment.CurrentDirectory,modelDirectory);
        string FileName(string file) => Path.Combine(modelDirectory,file);
        var config = new OfflineTtsConfig();
        config.Model.NumThreads = threads;
        config.Model.Supertonic = new() {
            DurationPredictor = FileName("duration_predictor.int8.onnx"),
            TextEncoder = FileName("text_encoder.int8.onnx"),
            VectorEstimator = FileName("vector_estimator.int8.onnx"),
            Vocoder = FileName("vocoder.int8.onnx"),
            TtsJson = FileName("tts.json"), UnicodeIndexer = FileName("unicode_indexer.bin"),
            VoiceStyle = FileName("voice.bin")
        };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in typeof(OfflineTtsSupertonicModelConfig).GetFields().OrderBy(f => f.Name))
        {
            using var input = File.OpenRead((string)f.GetValue(config.Model.Supertonic)!);
            hash.AppendData(SHA256.HashData(input));
        }
        Id = $"sherpa/2.0.4/supertonic3-int8/8steps/{threads}/{Convert.ToHexString(hash.GetHashAndReset())}";
        neural = new(config);
        if (neural.SampleRate <= 0 || speaker < 0 || speaker >= neural.NumSpeakers)
        {
            neural.Dispose();
            throw new ArgumentException("모델 또는 화자 오류");
        }
    }

    public Audio Generate(Request r,CancellationToken token)
    {
        if (r.Speaker<0 || r.Speaker>=neural.NumSpeakers) throw new ArgumentException("화자 범위 오류");
        var result = neural.GenerateWithConfig(r.Text, new() {
            Speed = r.Speed, Sid = r.Speaker, NumSteps = 8, Extra = new() { ["lang"] = "ko" }
        }, null);
        float[] samples;
        int rate;
        try { samples = result.Samples; rate = result.SampleRate; }
        finally { result.Dispose(); }
        var pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            BitConverter.TryWriteBytes(pcm.AsSpan(i*2), checked((short)(32767 * Math.Clamp(samples[i], -1f, 1f))));
        return new(rate, pcm);
    }

    public void Dispose() => neural.Dispose();
}
