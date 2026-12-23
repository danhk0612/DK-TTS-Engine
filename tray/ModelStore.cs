using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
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
}

internal static class ModelStore
{
    static readonly string App=AppContext.BaseDirectory;
    static readonly HttpClient Client=new() { Timeout=TimeSpan.FromMinutes(3) };
    static void Require(bool ok,string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    public static ModelInfo[] Bundled()
    {
        var list=JsonSerializer.Deserialize<ModelInfo[]>(File.ReadAllBytes(Path.Combine(App,"models.json")));
        if (list==null || !list.Select(m=>m.Id).SequenceEqual(new[]{"ppaso","supertonic"}))
            throw new InvalidDataException("모델 목록을 확인하세요.");
        foreach (var m in list)
        {
            string pattern=m.Id=="ppaso" ? @"^onnx/(acoustic|text_encoder|variance|vocoder)\.onnx(\.data)?\z"
                : @"^((duration_predictor|text_encoder|vector_estimator|vocoder)\.int8\.onnx|tts\.json|voice\.bin|unicode_indexer\.bin)\z";
            Require(Regex.IsMatch(m.Revision,@"^[a-f0-9]{40}\z") &&
                m.Files.Select(f=>f.Name).Distinct().Count()==(m.Id=="ppaso"?8:7) &&
                m.Files.All(f=>Regex.IsMatch(f.Name,pattern) && f.Size>0 && Regex.IsMatch(f.Hash,@"^[A-F0-9]{64}\z")),
                "모델 파일 목록 오류");
        }
        return list;
    }

    static ModelInfo? Current(string id)
    {
        if (Preferences.ActiveFolder(id) is not string path) return null;
        try
        {
            var data=JsonSerializer.Deserialize<ModelInfo>(File.ReadAllBytes(Path.Combine(path,"installed.json")));
            return data?.Id==id ? data : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
    public static string? Installed(string id)=>Current(id)?.Revision;

    internal static ModelInfo Resolve(ModelInfo basis,ModelInfo? current,JsonElement meta)
    {
        var revision=meta.GetProperty("sha").GetString();
        Require(revision!=null && Regex.IsMatch(revision,@"^[a-f0-9]{40}\z"),"모델 버전 정보 오류");
        var version=checked((int)meta.GetProperty("lastModified").GetDateTimeOffset().ToUnixTimeSeconds());
        var entries=meta.GetProperty("siblings").EnumerateArray().ToDictionary(x=>x.GetProperty("rfilename").GetString()!);
        foreach (var (path,blob) in basis.Fixed)
            Require(entries.TryGetValue(path,out var e) && e.GetProperty("blobId").GetString()==blob,
                $"{basis.Id} 구성 또는 약관이 변경됐습니다. 앱 호환판을 확인하세요.");
        var files=basis.Files.Select(f=>{
            Require(entries.TryGetValue(f.Name,out var e),"모델 파일 구성 변경");
            if (basis.Fixed.ContainsKey(f.Name)) return f;
            var hash=e.GetProperty("lfs").GetProperty("sha256").GetString()!.ToUpperInvariant();
            long size=e.GetProperty("size").GetInt64();
            Require(Regex.IsMatch(hash,@"^[A-F0-9]{64}\z") && size>0 && size<=256_000_000,"모델 크기 또는 해시 오류");
            return new ModelFile(f.Name,size,hash);
        }).ToArray();
        bool Same(ModelInfo m)=>files.SequenceEqual(m.Files);
        Require(version>=basis.Version && (revision!=basis.Revision || Same(basis)),"기본 모델 버전 또는 해시 불일치");
        var target=basis with { Revision=revision!,Version=version,Files=files };
        if (current!=null)
        {
            Require(version>=current.Version && (revision!=current.Revision || Same(current)),
                "서버에 더 오래된 버전 또는 다른 해시가 있습니다.");
            if (Same(current)) return target with { Revision=current.Revision, Version=current.Version };
        }
        return Same(basis) && current==null ? basis : target;
    }

    public static async Task<ModelInfo> CheckAsync(ModelInfo model,CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        string url=$"https://huggingface.co/api/models/{model.Repository}/revision/main?blobs=true";
        using var reply=await Client.GetAsync(url,deadline.Token).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        using var doc=JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(deadline.Token));
        return Resolve(model,Current(model.Id),doc.RootElement);
    }

    static async Task ProbeAsync(string id,string slot,CancellationToken token)
    {
        var info=new ProcessStartInfo(Path.Combine(App,"DK-TTS-Engine.exe")) {
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=App,ArgumentList={"--probe-model",id,slot}
        };
        using var child=Process.Start(info) ?? throw new IOException("모델 시험을 시작하지 못했습니다.");
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try { await child.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill(true);
            await child.WaitForExitAsync();
            token.ThrowIfCancellationRequested();
            throw new IOException("모델 시험 시간이 초과됐습니다.");
        }
        if (child.ExitCode!=0)
        {
            string reason=child.ExitCode switch {
                20 => "필수 DLL을 불러오지 못했습니다. 압축을 모두 풀었는지 확인하세요.",
                21 => "모델 또는 실행 파일을 찾을 수 없습니다.",
                22 => "모델 폴더 접근 권한을 확인하세요.",
                23 => "사용 가능한 메모리가 부족합니다.",
                24 => "시험 음성이 없거나 너무 짧습니다.",
                25 => "모델 초기화에 실패했습니다.",
                26 => "모델 로드 후 음성 생성에 실패했습니다.",
                _ => "시험 합성 프로세스가 비정상 종료됐습니다."
            };
            throw new IOException($"{reason} [{id} 0x{child.ExitCode:X8}] 기존 설치 상태를 유지합니다.");
        }
    }

    public static Task InstallAsync(ModelInfo model,IProgress<(long Done,long Total)> progress,CancellationToken token)
        => Task.Run(()=>InstallCore(model,progress,token),token);

    static async Task InstallCore(ModelInfo model,IProgress<(long Done,long Total)> progress,CancellationToken token)
    {
        string root=Preferences.ModelRoot(model.Id);
        Directory.CreateDirectory(root);
        foreach (var path in new[]{Path.Combine(App,"downloads"),root})
            Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint),"모델 폴더에 링크를 사용할 수 없습니다.");
        using var gate=new FileStream(Path.Combine(root,"install.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        Require((Current(model.Id)?.Version??0)<=model.Version,"최신 버전을 다시 확인하세요.");
        bool ppaso=model.Id=="ppaso";
        long done=0,total=model.Bytes+(ppaso ? 24_295_328 : 0);
        async Task Download(string url,string path,string hash,long size)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var ct=timeout.Token;
            using var response=await Client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,ct);
            response.EnsureSuccessStatusCode();
            await using var input=await response.Content.ReadAsStreamAsync(ct);
            await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer=new byte[81920];
            long length=0;
            while (true)
            {
                int n=await input.ReadAsync(buffer,ct);
                if (n==0) break;
                length+=n;
                Require(length<=size,"다운로드 크기 초과");
                digest.AppendData(buffer,0,n);
                await output.WriteAsync(buffer.AsMemory(0,n),ct);
                done+=n;
                progress.Report((done,total));
            }
            Require(length==size && Convert.ToHexString(digest.GetHashAndReset())==hash,
                "파일 검증 실패 · "+Path.GetFileName(path));
        }

        string slot=Guid.NewGuid().ToString("N"),stage=Path.Combine(root,slot);
        string temp=stage+".tmp", active=Path.Combine(root,"active");
        Directory.CreateDirectory(stage);
        bool committed=false;
        try
        {
            if (ppaso) await PpasoRuntime.PrepareAsync(App,stage,Download,token);
            string folder=Path.Combine(stage,ppaso ? @"ppaso\local\model" : "model");
            Directory.CreateDirectory(folder);
            foreach (var f in model.Files)
                await Download($"{model.Source}/resolve/{model.Revision}/{f.Name}",Path.Combine(folder,f.Name),f.Hash,f.Size);
            if (ppaso)
                File.AppendAllLines(Path.Combine(stage,"ppaso","model.sha256"),model.Files.Select(f=>$"{f.Hash}  {f.Name}"));
            await ProbeAsync(model.Id,slot,token);
            File.WriteAllBytes(Path.Combine(stage,"installed.json"),JsonSerializer.SerializeToUtf8Bytes(model));
            File.WriteAllText(temp,slot);
            token.ThrowIfCancellationRequested();
            File.Move(temp,active,true);
            committed=true;
        }
        finally
        {
            if (!committed)
            {
                File.Delete(temp);
                Directory.Delete(stage,true);
            }
        }
    }
}
