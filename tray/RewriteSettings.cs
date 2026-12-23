using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed record RewritePreset(string Id,string Name,string Mode,string Instruction)
{
    internal static readonly RewritePreset[] Builtins=CodexRewrite.Modes
        .Select(name=>new RewritePreset(name,name,name,"")).ToArray();
    internal bool Custom => Id!=Mode;
    public override string ToString() => Custom ? "내 설정 · "+Name : Name;

    internal void Validate()
    {
        if (!Guid.TryParseExact(Id,"N",out _) || Name==null || !CodexRewrite.Valid(Name,32) ||
            Name.Contains('\n') || Name.Trim()!=Name || !CodexRewrite.Modes.Contains(Mode) ||
            Instruction==null || !CodexRewrite.Valid(Instruction,300) || Instruction!=CodexRewrite.Normalize(Instruction))
            throw new InvalidDataException("이름은 한 줄 1~32자, 추가 지시문은 1~300자로 입력하세요. 제어 문자는 사용할 수 없습니다.");
    }
}

internal sealed record RewriteSettings(string FilePath,string Selected,RewritePreset[] Presets)
{
    internal static RewriteSettings Empty => new("",CodexRewrite.Modes[0],[]);
    internal IEnumerable<RewritePreset> All => RewritePreset.Builtins.Concat(Presets);

    internal RewriteSettings Validate()
    {
        if (FilePath==null || FilePath.Length>4096 || FilePath.Length>0 && !CodexProbe.LocalPath(FilePath))
            throw new InvalidDataException("로컬 Codex CLI 실행 파일 경로를 선택하세요.");
        if (Presets==null || Presets.Length>20 || Presets.Any(p=>p==null))
            throw new InvalidDataException("사용자 프리셋은 최대 20개입니다.");
        foreach (var p in Presets) p.Validate();
        if (All.Select(p=>p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=All.Count())
            throw new InvalidDataException("이미 사용 중인 이름입니다.");
        if (Presets.DistinctBy(p=>p.Id,StringComparer.OrdinalIgnoreCase).Count()!=Presets.Length ||
            !All.Any(p=>p.Id==Selected)) throw new InvalidDataException("기본 프리셋을 확인하세요.");
        return this;
    }

    internal RewriteSettings Put(RewritePreset preset)
    {
        var next=Presets.ToList();
        int i=next.FindIndex(p=>p.Id==preset.Id);
        if (i<0) next.Add(preset); else next[i]=preset;
        return (this with { Presets=next.ToArray() }).Validate();
    }

    internal RewriteSettings Remove(RewritePreset preset) => (this with {
        Selected=Selected==preset.Id ? preset.Mode : Selected,
        Presets=Presets.Where(p=>p.Id!=preset.Id).ToArray()
    }).Validate();
}

// Independent of HTTP settings. Compare exact bytes under the existing per-user lock.
internal sealed class RewriteStore(string root)
{
    static readonly JsonSerializerOptions Json=new() { RespectRequiredConstructorParameters=true,
        AllowDuplicateProperties=false,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow };
    readonly string path=Path.Combine(root,"codex-rewrite.json");
    byte[]? original;
    internal RewriteSettings Value { get; private set; }=RewriteSettings.Empty;
    internal bool Damaged { get; private set; }
    internal bool Unavailable { get; private set; }

    byte[]? Read()
    {
        try
        {
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if (stream.Length>128*1024) throw new IOException();
            byte[] bytes=new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal RewriteStore Load()
    {
        Unavailable=Damaged=false;
        Value=RewriteSettings.Empty;
        try
        {
            original=Read();
            if (original!=null) Value=JsonSerializer.Deserialize<RewriteSettings>(original,Json)?.Validate()
                ?? throw new InvalidDataException();
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException)
        { Damaged=true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Unavailable=true; }
        return this;
    }

    internal void Save(RewriteSettings next,bool recover=false)
    {
        if (Unavailable || Damaged && !recover) throw new IOException();
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(next.Validate(),Json);
        Preferences.Exclusive(()=>{
            var latest=Read();
            if ((latest==null)!=(original==null) || !latest.AsSpan().SequenceEqual(original))
                throw new InvalidDataException("다른 창에서 설정이 변경됐습니다. 문장 가공 창을 다시 여세요.");
            Directory.CreateDirectory(root);
            string tmp=Path.Combine(root,$"codex-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(tmp,bytes);
                if (Damaged) File.Replace(tmp,path,Path.Combine(root,$"codex-rewrite.corrupt-{Guid.NewGuid():N}.json"));
                else File.Move(tmp,path,true);
            }
            finally { File.Delete(tmp); }
        });
        original=bytes;
        Value=next;
        Damaged=false;
    }
}
