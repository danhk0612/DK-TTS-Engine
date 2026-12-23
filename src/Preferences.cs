using System.Text.Json;
using System.Reflection;

static class ProductBuild
{
    public static readonly string Version=typeof(ProductBuild).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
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

    internal static string? ActiveFolder(string name)
    {
        var root=ModelRoot(name);
        string id;
        try { id=File.ReadAllText(Path.Combine(root,"active")); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        if (!Guid.TryParseExact(id,"N",out var guid)) return null;
        var folder=Path.Combine(root,guid.ToString("N"));
        return File.Exists(Path.Combine(folder,"installed.json")) ? folder : null;
    }

    internal static bool Available(string name) =>
        Edition!="Download" || name=="windows" || ActiveFolder(name)!=null;

    // Downloaded models are local to the installation. Their absence must not change the saved voice.
    Preferences ForInstallation() => Engines.Contains(Engine) ? this :
        this with { Engine=Engines[0], Speaker=0, Speed=1 };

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

    public bool HttpEnabled { get; init; }
    public int Port { get; init; } = 18765;
    public bool RunAtLogin { get; init; }

    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DK TTS Engine");

    public Preferences Validate()
    {
        if (Engine is not ("ppaso" or "windows" or "supertonic") || Threads is < 1 or > 2 ||
            Speaker < 0 || Speed is < 0.5f or > 2 || !float.IsFinite(Speed) ||
            (Engine=="ppaso" && (Speed is < 0.8f or > 1.2f || Speaker!=0)) ||
            CacheLimitMiB is < 1 or > 1048576 || CacheDays is < 1 or > 3650 ||
            OutputHours is < 1 or > 87600 ||
            Volume is < 0 or > 100 || Device==null || Port is < 1024 or > 65535)
            throw new InvalidDataException("저장된 음성 또는 웹 서버 설정을 확인하세요.");
        _ = Entries();
        return this;
    }

    static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties=false, WriteIndented=true };

    // Reads are lock-free. Serialize only replacements and recovery across processes.
    static void Exclusive(Action operation)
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

    static Preferences? Read(string path)
    {
        try
        {
            using var file = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<Preferences>(file,Json)?.Validate().ForInstallation();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new(); }
        catch (Exception e) when (e is JsonException or InvalidDataException) { return null; }
    }

    static Preferences Recover(string path)
    {
        // Another process may have repaired or replaced the file since the initial read.
        if (Read(path) is { } valid) return valid;
        string backup = Path.Combine(Path.GetDirectoryName(path)!, $"settings.corrupt-{Guid.NewGuid():N}.json");
        File.Move(path,backup);
        return new();
    }

    public static Preferences Load(string root)
    {
        string path = Path.Combine(root,"settings.json");
        if (Read(path) is { } valid) return valid;
        Preferences? recovered = null;
        Exclusive(() => recovered = Recover(path));
        return recovered!;
    }

    public void Save(string root, Preferences? expected = null)
    {
        Validate();
        Directory.CreateDirectory(root);
        var path = Path.Combine(root,"settings.json");
        var temp = path+"."+Guid.NewGuid()+".tmp";
        try
        {
            File.WriteAllText(temp,JsonSerializer.Serialize(this,Json));
            Exclusive(() =>
            {
                var current = Recover(path);
                if (expected!=null && expected!=current)
                    throw new IOException("다른 세션에서 설정이 변경됐습니다. 트레이 앱을 다시 열어 주세요.");
                File.Move(temp,path,true);
            });
        }
        finally { File.Delete(temp); }
    }
}
