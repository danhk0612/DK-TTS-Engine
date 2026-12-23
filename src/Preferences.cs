using System.Text.Json;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

internal sealed record ModelFile(string Name,long Size,string Hash);
internal sealed record ModelInfo(string Id,string Revision,int Version,ModelFile[] Files,Dictionary<string,string> Fixed)
{
    [JsonIgnore] public string Repository => Id switch {
        "ppaso"=>"akamotaco/ppaso-tts-v1",
        "supertonic"=>"csukuangfj2/sherpa-onnx-supertonic-3-tts-int8-2026-05-11",
        _=>throw new InvalidDataException("지원하지 않는 모델입니다.")
    };
    [JsonIgnore] public string Source=>"https://huggingface.co/"+Repository;
    [JsonIgnore] public long Bytes=>Files.Sum(f=>f.Size);

    internal bool Valid()
    {
        if (Id is not ("ppaso" or "supertonic") || Version<=0 || Revision is not { Length:40 } ||
            !Regex.IsMatch(Revision,@"^[a-f0-9]{40}\z") || Files?.Length!=(Id=="ppaso"?8:7)) return false;
        string pattern=Id=="ppaso" ? @"^onnx/(acoustic|text_encoder|variance|vocoder)\.onnx(\.data)?\z"
            : @"^((duration_predictor|text_encoder|vector_estimator|vocoder)\.int8\.onnx|tts\.json|voice\.bin|unicode_indexer\.bin)\z";
        return Files.All(f=>f is { Name:not null, Size:>0, Hash:{ Length:64 } } &&
            Regex.IsMatch(f.Name,pattern) && Regex.IsMatch(f.Hash,@"^[A-F0-9]{64}\z")) &&
            Files.Select(f=>f.Name).Distinct().Count()==Files.Length;
    }
}

static class ProductBuild
{
    public static readonly string Version=typeof(ProductBuild).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    internal static void CheckResident(string? version,string? edition)
    {
        if (version!=Version || edition!=Preferences.Edition)
            throw new IOException("실행 중인 엔진이 다른 버전 또는 배포판입니다. 기존 트레이와 엔진을 종료한 뒤 다시 실행하세요.");
    }
}

sealed record EngineSpec(string Label,decimal MinSpeed,decimal MaxSpeed,int? VoiceCount,bool UsesThreads,bool RequiresModel)
{
    static readonly EngineSpec Ppaso=new("Ppaso-TTS",0.8m,1.2m,1,true,true);
    static readonly EngineSpec Supertonic=new("Supertonic 3",0.5m,2m,10,true,true);
    static readonly EngineSpec Windows=new("Windows 음성",0.5m,2m,null,false,false);

    public static EngineSpec? Find(string name) => name switch {
        "ppaso"=>Ppaso, "supertonic"=>Supertonic, "windows"=>Windows, _=>null
    };
    public static EngineSpec For(string name) => Find(name) ?? throw new ArgumentException("엔진 이름 오류");
    public bool AcceptsSpeed(float speed) => speed >= (float)MinSpeed && speed <= (float)MaxSpeed;
    // Installed voices and the actual ONNX speaker count are checked by the provider.
    public bool AcceptsSpeaker(int speaker) => speaker>=0 && (VoiceCount!=1 || speaker==0);
}

sealed record ElevenOptions
{
    public string ModelId { get; init; } = "";
    public string VoiceId { get; init; } = "";
    public string HttpPairs { get; init; } = "";
    internal IEnumerable<(string Model,string Voice)> Pairs()
    {
        if (Ready) yield return (ModelId,VoiceId);
        if (HttpPairs=="") yield break;
        foreach (string pair in HttpPairs.Split('\n'))
        {
            int split=pair.IndexOf(':');
            var entry=(pair[..split],pair[(split+1)..]);
            if (entry!=(ModelId,VoiceId)) yield return entry;
        }
    }

    internal bool Allows(string model,string voice) => (ModelId==model && VoiceId==voice) ||
        (HttpPairs!="" && Pairs().Contains((model,voice)));

    public bool HttpStream { get; init; }
    public bool HttpAudio { get; init; }
    public bool HttpPlay { get; init; }
    public bool HttpCache { get; init; }
    public int DayLimit { get; init; }
    public int MonthLimit { get; init; }
    public decimal Speed { get; init; } = 1m;
    public decimal Stability { get; init; } = 0.50m;
    public decimal Similarity { get; init; } = 0.75m;

    internal bool HasAccess => Ready && (HttpAudio || HttpPlay || HttpStream);
    internal static bool ValidId(string? id) => id is { Length: >0 and <=128 } &&
        id.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    internal bool Ready => (ValidId(ModelId) || OpenAiSpeech.Models.Contains(ModelId)) && ValidId(VoiceId);
    internal void Validate(bool openAi=false)
    {
        if (HttpPairs==null || HttpPairs.Length>8255) throw new InvalidDataException("HTTP 음성 목록 길이를 확인하세요.");
        if (HttpPairs!="")
        {
            var pairs=HttpPairs.Split('\n');
            if (pairs.Length>32 || pairs.Distinct().Count()!=pairs.Length)
                throw new InvalidDataException("중복 없이 공급자별로 32개까지 추가할 수 있습니다.");
            foreach (var pair in pairs)
            {
                var parts=pair.Split(':');
                if (parts.Length!=2 || !(openAi
                    ? OpenAiSpeech.Models.Contains(parts[0]) && OpenAiSpeech.Voices.Contains(parts[1])
                    : ValidId(parts[0]) && ValidId(parts[1])))
                    throw new InvalidDataException("HTTP 호출용 모델과 화자 조합을 확인하세요.");
            }
        }
        if (DayLimit is < 0 or > 100000000 || MonthLimit is < 0 or > 100000000)
            throw new InvalidDataException("클라우드 전송 한도를 확인하세요.");
        if ((!openAi && ModelId!="" && !ValidId(ModelId)) || (VoiceId!="" && !ValidId(VoiceId)))
            throw new InvalidDataException("ElevenLabs 모델 또는 화자 ID를 확인하세요.");
        if (Speed is < 0.7m or > 1.2m || Stability is < 0 or > 1 || Similarity is < 0 or > 1 ||
            decimal.Round(Speed,2)!=Speed || decimal.Round(Stability,2)!=Stability || decimal.Round(Similarity,2)!=Similarity)
            throw new InvalidDataException("클라우드 속도와 안정성, 유사도를 확인하세요.");
    }
}

sealed record Preferences
{
    public static readonly string Edition = ReadEdition();
    public static readonly string[] Engines = Edition switch {
        "Download" => ["windows","ppaso","supertonic"],
        "Lite" => ["windows"], "Standard" => ["ppaso","windows"], _ => ["ppaso","supertonic","windows"]
    };
    static string ReadEdition()
    {
        string path=Path.Combine(Path.GetDirectoryName(typeof(Preferences).Assembly.Location)!,"edition.txt");
        if (!File.Exists(path)) return "Full";
        string edition=File.ReadAllText(path).Trim();
        return edition is "Download" or "Full" or "Standard" or "Lite" ? edition : throw new InvalidDataException("패키지 판 정보 오류");
    }
    internal static string ModelRoot(string name)
    {
        if (name is not ("ppaso" or "supertonic")) throw new ArgumentException("모델 이름 오류");
        return Path.Combine(AppContext.BaseDirectory,"downloads",name);
    }

    internal static string? ActiveFolder(string name)=>InstalledModel(name,ModelRoot(name))?.Folder;

    internal static (string Folder,ModelInfo Info)? InstalledModel(string name,string root)
    {
        try
        {
            string pointer=Path.Combine(root,"active");
            if (!File.Exists(pointer) || new FileInfo(pointer).Length>128 ||
                !Guid.TryParseExact(File.ReadAllText(pointer),"N",out var guid)) return null;
            var folder=Path.Combine(root,guid.ToString("N"));
            using var file=File.OpenRead(Path.Combine(folder,"installed.json"));
            if (file.Length>1024*1024) return null;
            var data=JsonSerializer.Deserialize<ModelInfo>(file);
            if (data==null || data.Id!=name || !data.Valid()) return null;
            var model=Path.Combine(folder,name=="ppaso" ? @"ppaso\local\model" : "model");
            foreach (var item in data.Files)
                if (new FileInfo(Path.Combine(model,item.Name)).Length!=item.Size) return null;
            if (name=="ppaso")
                foreach (string part in new[]{"local/python/python.exe","worker.py","reading.py","requirements.txt","model.sha256"})
                    if (!File.Exists(Path.Combine(folder,"ppaso",part))) return null;
            return (folder,data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static bool Available(string name) =>
        Edition!="Download" || name=="windows" || ActiveFolder(name)!=null;

    // Downloaded models are local to the installation. Their absence must not change the saved voice.
    Preferences ForInstallation() => Engines.Contains(Engine) ? this :
        this with { Engine=Engines[0], Speaker=0, Speed=1 };

    public ElevenOptions OpenAi { get; init; } = new() { ModelId="gpt-realtime-2.1-mini",VoiceId="marin" };
    public ElevenOptions Eleven { get; init; } = new();
    public HttpsOptions Https { get; init; } = new();
    public string LocalAudio { get; init; } = "open";
    public string LocalPlay { get; init; } = "open";
    public bool LocalCatalog { get; init; }
    public bool LocalStatus { get; init; }
    internal string LocalMode(bool play) => play ? LocalPlay : LocalAudio;
    public int HttpPerMinute { get; init; }
    public string IpRules { get; init; } = "";
    internal bool OnlyServicesChanged(Preferences previous) =>
        this!=previous && (this with { LocalAudio=previous.LocalAudio,LocalPlay=previous.LocalPlay,LocalStatus=previous.LocalStatus,LocalCatalog=previous.LocalCatalog,
            OpenAi=previous.OpenAi,Eleven=previous.Eleven,IpRules=previous.IpRules,HttpPerMinute=previous.HttpPerMinute })==previous;

    public string Engine { get; init; } = Engines[0];
    public int Threads { get; init; } = 2;
    public int Speaker { get; init; }
    public float Speed { get; init; } = 1;
    public int Volume { get; init; } = 100;
    public string Device { get; init; } = "";
    public bool CacheEnabled { get; init; } = true;
    public bool AutoCleanup { get; init; }
    public int CacheLimitMiB { get; init; } = 512;
    public int CacheDays { get; init; } = 30;
    public int OutputHours { get; init; } = 24;
    public string Pronunciations { get; init; } = "";

    Dictionary<string,string> Entries() => ParseEntries(Pronunciations,out _);

    internal static Dictionary<string,string> ParseEntries(string text,out int errorLine)
    {
        errorLine=0;
        if (text==null || text.Length>8192)
            throw new InvalidDataException("사전은 최대 8,192자입니다.");
        var entries = new Dictionary<string,string>(StringComparer.Ordinal);
        string[] lines=text.ReplaceLineEndings("\n").Split('\n');
        foreach (string raw in lines)
        {
            errorLine++;
            string line=raw.Trim();
            if (line.Length==0) continue;
            var pair=line.Split('=',StringSplitOptions.TrimEntries);
            if (pair.Length!=2 || pair.Any(s=>s.Length==0))
                throw new InvalidDataException($"{errorLine}번째 줄에 원문=발음 형식으로 입력하세요.");
            if (pair.Any(s=>s.Length>100))
                throw new InvalidDataException($"{errorLine}번째 줄의 원문과 발음은 각각 100자까지 입력하세요.");
            if (pair.Any(s=>s.Any(char.IsControl)))
                throw new InvalidDataException($"{errorLine}번째 줄에서 탭 등 제어 문자를 제거하세요.");
            if (pair.Any(s=>!s.Any(char.IsLetterOrDigit)))
                throw new InvalidDataException($"{errorLine}번째 줄의 원문과 발음에 각각 문자나 숫자를 포함하세요.");
            if (!entries.TryAdd(pair[0],pair[1]))
            {
                int first=Array.FindIndex(lines,s=>s.Split('=',2)[0].Trim()==pair[0])+1;
                throw new InvalidDataException($"{errorLine}번째 줄의 원문이 {first}번째 줄과 중복됩니다.");
            }
        }
        errorLine=0;
        return entries;
    }

    // Line indexes are zero-based. A null index appends a new entry.
    internal static string EditEntry(string draft,int? index,string original,string reading)
    {
        foreach (var field in new[]{original,reading})
        {
            if (string.IsNullOrWhiteSpace(field)) throw new InvalidDataException("원문과 발음을 모두 입력하세요.");
            if (field.Contains('=') || field.ReplaceLineEndings("\n").Any(char.IsControl))
                throw new InvalidDataException("등호, 줄바꿈, 탭은 사용할 수 없습니다.");
        }
        string entry=original.Trim()+"="+reading.Trim();
        string next=draft.ReplaceLineEndings("\n");
        if (index is int row)
        {
            string[] lines=next.Split('\n');
            if (row<0 || row>=lines.Length || string.IsNullOrWhiteSpace(lines[row]))
                throw new InvalidDataException("수정할 항목에 커서를 놓으세요.");
            lines[row]=entry;
            next=string.Join('\n',lines);
        }
        else next+=(next.Length==0 || next.EndsWith('\n') ? "" : "\n")+entry;
        ParseEntries(next,out _);
        return next;
    }

    public string ApplyDictionary(string text)
    {
        if (Pronunciations.Length==0) return text;
        var entries=Entries().OrderByDescending(p=>p.Key.Length).ToArray();
        static bool Joined(char c) => char.IsAsciiLetterOrDigit(c) || c=='_';
        var result = new System.Text.StringBuilder();
        for (int i=0;i<text.Length;)
        {
            bool found=false;
            foreach (var (key,value) in entries)
            {
                int end=i+key.Length;
                if (!text.AsSpan(i).StartsWith(key,StringComparison.Ordinal) ||
                    (i>0 && Joined(key[0]) && Joined(text[i-1])) ||
                    (end<text.Length && Joined(key[^1]) && Joined(text[end]))) continue;
                result.Append(value);
                i=end;
                found=true;
                break;
            }
            if (!found) result.Append(text[i++]);
            if (result.Length>100) throw new ArgumentException("사전 적용 후 100자를 초과했습니다.");
        }
        return result.ToString();
    }

    // HTTP-only selector. Never replace the user's local synthesis settings.
    internal const string CloudEngine="cloud-only";
    public bool CloudOnly { get; init; }
    internal string EngineFor(string mode) => mode=="http" && CloudOnly ? CloudEngine : Engine;
    public bool HttpEnabled { get; init; }
    public int Port { get; init; } = 18765;
    public bool RunAtLogin { get; init; }

    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DK TTS Engine");

    public Preferences Validate()
    {
        if (EngineSpec.Find(Engine) is not { } spec || Threads is < 1 or > 2 ||
            !spec.AcceptsSpeaker(Speaker) || !spec.AcceptsSpeed(Speed) ||
            CacheLimitMiB is < 1 or > 1048576 || CacheDays is < 1 or > 3650 ||
            OutputHours is < 1 or > 87600 ||
            Volume is < 0 or > 100 || Device==null || Port is < 1024 or > 65535)
            throw new InvalidDataException("저장된 음성 또는 웹 서버 설정을 확인하세요.");
        if (Eleven==null) throw new InvalidDataException("ElevenLabs 설정을 확인하세요.");
        Eleven.Validate();
        if (OpenAi==null || !OpenAiSpeech.Models.Contains(OpenAi.ModelId) || !OpenAiSpeech.Voices.Contains(OpenAi.VoiceId))
            throw new InvalidDataException("OpenAI 모델과 화자를 확인하세요.");
        OpenAi.Validate(openAi:true);
        if (Https==null) throw new InvalidDataException("HTTPS 설정이 필요합니다.");
        Https.Validate();
        if (LocalAudio is not ("open" or "key" or "deny") || LocalPlay is not ("open" or "key" or "deny"))
            throw new InvalidDataException("로컬 API 권한을 확인하세요.");
        if (HttpPerMinute is <0 or >6000) throw new InvalidDataException("분당 요청 수는 0~6000입니다.");
        _ = IpPolicy.Parse(IpRules);
        _ = Entries();
        return this;
    }

    static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties=false, WriteIndented=true };

    // Reads are lock-free. Serialize only replacements and recovery across processes.
    internal static void Exclusive(Action operation)
    {
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        using var gate = new Mutex(false,@"Global\DK-TTS-Preferences-" + user.User!.Value);
        try
        {
            if (!gate.WaitOne(5000)) throw new IOException("설정 저장 대기 시간이 초과됐습니다.");
        }
        catch (AbandonedMutexException) { }
        try { operation(); }
        finally { gate.ReleaseMutex(); }
    }

    internal const string SettingsFile="settings-v1.1.json";
    const string LegacyFile="settings.json";
    const string InitializedFile="settings-v1.1.initialized";
    const string OriginalFile="settings.before-1.1.json";

    // Never fall back to the less restrictive legacy file after a quarantine or migration.
    static string Source(string root)
    {
        string path=Path.Combine(root,SettingsFile);
        try { File.GetAttributes(path); }
        catch (DirectoryNotFoundException) { return path; }
        catch (FileNotFoundException)
        {
            string legacy=Path.Combine(root,LegacyFile);
            if (!File.Exists(Path.Combine(root,InitializedFile)) && !File.Exists(Path.Combine(root,OriginalFile)) &&
                !Directory.EnumerateFiles(root,"settings.corrupt-v1.1-*.json").Any() &&
                (File.Exists(legacy) || !Directory.EnumerateFiles(root,"settings.corrupt-*.json").Any()))
                return legacy;
        }
        return path;
    }

    static Preferences? Read(string path,bool http=false)
    {
        try
        {
            using var file = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<Preferences>(file,Json)?.Validate().ForInstallation();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // A quarantined settings file is not an anonymous first installation.
            if (http && e is FileNotFoundException &&
                Path.GetFileName(path)==SettingsFile) return null;
            return new();
        }
        catch (Exception e) when (e is JsonException or InvalidDataException) { return null; }
    }

    internal sealed class HttpSettingsException : IOException { }
    internal static Preferences HttpSettings(string root,HttpsOptions? expected=null)
    {
        var prefs=Read(Source(root),http:true) ?? throw new HttpSettingsException();
        if (expected!=null && expected!=prefs.Https) throw new HttpSettingsException();
        return prefs;
    }

    internal static ElevenOptions SavedLimits(string root)
    {
        return Read(Source(root),http:true)?.Eleven ?? throw new IOException("저장된 한도를 확인할 수 없습니다.");
    }

    static Preferences Recover(string path)
    {
        // Another process may have repaired or replaced the file since the initial read.
        if (Read(path) is { } valid) return valid;
        string generation=Path.GetFileName(path)==SettingsFile ? "v1.1-" : "";
        string backup = Path.Combine(Path.GetDirectoryName(path)!, $"settings.corrupt-{generation}{Guid.NewGuid():N}.json");
        File.Move(path,backup);
        return new();
    }

    public static Preferences Load(string root)
    {
        if (Read(Source(root)) is { } valid) return valid;
        Preferences? recovered = null;
        Exclusive(() => recovered = Recover(Source(root)));
        return recovered!;
    }

    public void Save(string root, Preferences? expected = null)
    {
        Validate();
        Directory.CreateDirectory(root);
        var path = Path.Combine(root,SettingsFile);
        var temp = path+"."+Guid.NewGuid()+".tmp";
        try
        {
            File.WriteAllText(temp,JsonSerializer.Serialize(this,Json));
            Exclusive(() =>
            {
                string source=Source(root);
                var current = Recover(source);
                if (expected!=null && expected!=current)
                    throw new IOException("다른 세션에서 설정이 변경됐습니다. 트레이 앱을 다시 열어 주세요.");
                if (source!=path && File.Exists(source))
                {
                    // Both generations use this mutex. Publish the old bytes as the new
                    // baseline before changing them, so a reader always has a valid file.
                    string legacyTemp=temp+".legacy";
                    try
                    {
                        var legacy=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(source))!.AsObject();
                        legacy[nameof(HttpEnabled)]=false;
                        File.WriteAllText(legacyTemp,legacy.ToJsonString(Json));
                        File.Replace(legacyTemp,source,path);
                        File.Replace(temp,path,Path.Combine(root,OriginalFile));
                    }
                    finally { File.Delete(legacyTemp); }
                }
                else
                {
                    // A missing active file after setup must not restore legacy anonymous HTTP access.
                    string marker=Path.Combine(root,InitializedFile);
                    if (!File.Exists(marker))
                        using (File.Create(marker)) { }
                    File.Move(temp,path,true);
                }
            });
        }
        finally { File.Delete(temp); }
    }
}
