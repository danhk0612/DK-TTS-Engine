using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

var start = Stopwatch.StartNew();
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var options = new Dictionary<string,string>();
string Option(string key, string fallback) => options.GetValueOrDefault("--"+key,fallback);
try
{
    if (args is ["--probe-model", var model, var slot] && Preferences.Edition=="Download" &&
        Guid.TryParseExact(slot,"N",out var id))
    {
        var path=Path.Combine(Preferences.ModelRoot(model),id.ToString("N"));
        bool loaded=false;
        try
        {
            using var probe=new Engine(model,2,0,probe:path);
            loaded=true;
            var sample=probe.Generate(new Request("시험입니다."));
            return sample.Pcm.Length>2048 && sample.Pcm.Any(b=>b!=0) ? 0 : 24;
        }
        catch (Exception ex)
        {
            // Return only a category. Native loader messages can include private paths.
            return ex.GetBaseException() switch {
                DllNotFoundException or BadImageFormatException or EntryPointNotFoundException => 20,
                FileNotFoundException or DirectoryNotFoundException => 21,
                UnauthorizedAccessException => 22,
                OutOfMemoryException => 23,
                _ => loaded ? 26 : 25
            };
        }
    }
    if (args is ["--version"])
    {
        Console.WriteLine($"DK TTS Engine {ProductBuild.Version} ({Preferences.Edition}, Windows x64)");
        return 0;
    }
    for (int i=0; i<args.Length; i++)
    {
        string flag = args[i];
        string value = flag switch {
            "--play" or "--return-path" => "",
            "--engine" or "--threads" or "--speaker" or "--speed" or "--mode" or "--text" or
            "--hours" or "--port" or "--output" or "--run" or "--others" when i+1<args.Length => args[++i],
            _ => throw new ArgumentException("옵션 또는 옵션 값 오류")
        };
        if (!options.TryAdd(flag,value)) throw new ArgumentException("옵션 중복");
    }
    var mode = Option("mode","render");
    bool resident = mode is "render" or "start" or "status" or "stop" or "http" or "http-stop" or "play-stop" or "queue-clear";
    if (mode is not ("http" or "test-http") && options.ContainsKey("--port")) throw new ArgumentException("포트는 http 모드에서만 설정합니다.");
    string root = Preferences.Root;
    var defaults = mode is "render" or "start" or "http" ? Preferences.Load(root) : new Preferences();
    int port = int.Parse(Option("port",defaults.Port.ToString()));
    if (port is < 1024 or > 65535) throw new ArgumentException("포트 범위 1024~65535");
    var name = Option("engine",resident ? defaults.EngineFor(mode) : "supertonic");
    if (name==Preferences.CloudEngine && mode!="http")
        throw new ArgumentException("cloud-only는 HTTP 서버에서만 사용할 수 있습니다.");
    bool same = resident && name==defaults.Engine;
    int threads = int.Parse(Option("threads",same ? defaults.Threads.ToString() : "1"));
    int speaker = int.Parse(Option("speaker",same ? defaults.Speaker.ToString() : "0"));
    if (mode=="cache-clear")
    {
        if (options.Count!=1) throw new ArgumentException("캐시 비우기는 단독으로 실행하세요.");
        Console.WriteLine(Retention.ClearCache(root));
        return 0;
    }
    if (mode=="voices")
    {
        using var speech = new System.Speech.Synthesis.SpeechSynthesizer();
        var voices = speech.GetInstalledVoices().Where(v => v.Enabled && v.VoiceInfo.Culture.Name=="ko-KR");
        Console.WriteLine(JsonSerializer.Serialize(voices.Select(v => v.VoiceInfo.Name)));
        return 0;
    }
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    JsonElement Cases() => JsonDocument.Parse(File.ReadAllText("인계문서_데이터/cases.json")).RootElement;
    if (mode=="test-http") { Tests.HttpPlayback(root,port); return 0; }
    if (mode=="test-soak")
    {
        double hours=double.Parse(Option("hours","72"));
        if (!double.IsFinite(hours) || hours is < 0.001 or > 72) throw new ArgumentException("시험 시간은 0.001~72시간입니다.");
        Resident.Soak(hours,Guid.Parse(Option("run","")),stop.Token);
        return 0;
    }
    if (options.ContainsKey("--hours")) throw new ArgumentException("--hours는 test-soak에서만 지원합니다.");
    if (mode=="test-storage") { StorageTiming.Run(stop.Token); return 0; }
    if (mode=="test-endurance") { Resident.Endurance(stop.Token); return 0; }
    if (mode=="test-stability") { StorageTests.Run(); PreferenceTests.Run(); RetentionTests.Run(); WorkerTests.Run(); return 0; }
    if (mode=="fake") { Tests.Run(Cases(),root,"fake"); return 0; }
    if (mode=="serve")
    {
        // Resolve only the packaged layout or this project's two build layouts.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        if (!Directory.Exists(Path.Combine(dir.FullName,"ppaso")))
        {
            if (dir.Parent?.Name=="publish") dir = dir.Parent.Parent!;
            else if (dir.Parent?.Parent?.Parent?.Name=="bin" && dir.Parent.Parent.Parent.Parent?.Name=="src")
                dir = dir.Parent.Parent.Parent.Parent.Parent!;
        }
        Directory.SetCurrentDirectory(dir.FullName);
        Resident.Serve(root,stop.Token);
        return 0;
    }
    if (resident)
    {
        bool play = options.ContainsKey("--play");
        bool output = options.TryGetValue("--output", out var target);
        if (play && (output || options.ContainsKey("--return-path")) ||
            mode!="render" && (play || output || options.ContainsKey("--text") || options.ContainsKey("--return-path")))
            throw new ArgumentException("호출 방식이 서로 충돌합니다.");
        Request? input = mode=="render" ? new Request(Option("text",""),float.Parse(Option("speed",same ? defaults.Speed.ToString() : "1")),speaker).Normalize() : null;
        if (output) target = Path.GetFullPath(target!);
        var reply = Resident.Call(new(mode,new(name,threads,speaker),input,play,port),stop.Token);
        if (output)
        {
            string source = reply!;
            if (Path.GetDirectoryName(source)!=Path.Combine(root,"output") ||
                !Guid.TryParseExact(Path.GetFileNameWithoutExtension(source),"D",out _) ||
                Path.GetExtension(source)!=".wav")
                throw new InvalidDataException("반환 파일 오류");
            try { Cache.Copy(source,target!,stop.Token); }
            finally { File.Delete(source); }
            reply = target;
        }
        if (reply != null) Console.WriteLine(reply);
        return 0;
    }
    using var engine = new Engine(name, threads, speaker);
    double load = start.Elapsed.TotalMilliseconds;
    var cases = Cases();
    if (mode=="test") { Tests.Run(cases,root,engine.Id,engine.Generate); return 0; }
    if (mode=="restart")
    {
        string run = Guid.Parse(Option("run","")).ToString();
        var persistent = new Cache(Path.Combine(root,"restart",run),engine.Id,engine.Generate);
        persistent.Render(new Request("재시작 시험입니다."),Path.Combine(root,"restart",run,"out.wav"));
        Console.WriteLine(engine.Calls);
        return 0;
    }
    var corpus = cases.GetProperty("corpus").EnumerateArray().Select(x => new Request(x.GetString()!,1,speaker).Normalize()).ToArray();
    string tag = name + threads;
    var folder = Path.Combine("results",tag);
    Directory.CreateDirectory(folder);
    var test = new Cache(Path.Combine(root,"bench",tag),engine.Id,engine.Generate);
    if (mode == "cold")
    {
        var time = Stopwatch.StartNew();
        var first = engine.Generate(corpus[0]);
        double gen = time.Elapsed.TotalMilliseconds;
        var file = Path.Combine(folder, "cold.wav");
        File.Delete(file);
        first.Write(file);
        if (!Audio.Valid(file)) throw new InvalidDataException();
        Console.WriteLine($"{tag},{load:F3},{gen:F3},{start.Elapsed.TotalMilliseconds:F3},{first.Seconds:F3}");
        return 0;
    }
    if (mode != "bench") throw new ArgumentException("mode");
    File.WriteAllText(Path.Combine(folder,"engine.txt"),engine.Id);
    engine.Generate(corpus[0]);
    using var proc = Process.GetCurrentProcess();
    TimeSpan Cpu() => proc.TotalProcessorTime + (engine.Worker?.TotalProcessorTime ?? TimeSpan.Zero);
    long ws = 0, priv = 0;
    void Sample()
    {
        lock(proc)
        {
            proc.Refresh();
            engine.Worker?.Refresh();
            ws = Math.Max(ws,proc.WorkingSet64 + (engine.Worker?.WorkingSet64 ?? 0));
            priv = Math.Max(priv,proc.PrivateMemorySize64 + (engine.Worker?.PrivateMemorySize64 ?? 0));
        }
    }
    Sample();
    long idleWs = ws, idlePrivate = priv;
    using var timer = new Timer(_ => Sample(),null,10,10);
    using var csv = new StreamWriter(Path.Combine(folder,"raw.csv")) { AutoFlush = true };
    csv.WriteLine("caseId,mode,run,ms,cpuMs,seconds,rtf,calls,wsMax,privateMax,idleWs,idlePrivate");
    for (int i=0; i<corpus.Length; i++)
    {
        var request = corpus[i];
        string wav = Path.Combine(folder,$"{i+1}.wav");
        int count = i==0 ? 30 : int.Parse(Option("others","1"));
        foreach (var kind in new[]{"pure","miss","hit"})
        for (int j=1; j<=count; j++)
        {
            stop.Token.ThrowIfCancellationRequested();
            if (kind=="miss" && File.Exists(test.PathFor(request))) File.Delete(test.PathFor(request));
            int before = engine.Calls;
            var cpu = Cpu();
            var time = Stopwatch.StartNew();
            Audio? audio = null;
            if (kind=="pure") audio = engine.Generate(request);
            else test.Render(request,wav,stop.Token);
            double ms = time.Elapsed.TotalMilliseconds;
            double used = (Cpu()-cpu).TotalMilliseconds;
            Sample();
            if (audio == null && !Audio.Valid(wav)) throw new InvalidDataException();
            double seconds = audio?.Seconds ?? (new FileInfo(wav).Length-84)/(2d*BitConverter.ToInt32(File.ReadAllBytes(wav),24));
            int calls = engine.Calls-before;
            if (calls != (kind=="hit"?0:1)) throw new Exception("호출 횟수 불일치");
            string rtf = calls==0 ? "" : (ms/seconds/1000).ToString("F6");
            csv.WriteLine($"{i+1},{kind},{j},{ms:F3},{used:F3},{seconds:F4},{rtf},{calls},{ws},{priv},{idleWs},{idlePrivate}");
        }
    }
    return 0;
}
catch(Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
