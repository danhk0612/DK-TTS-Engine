using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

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
        if (list==null || list.Any(m=>m is null || !m.Valid()) || !list.Select(m=>m.Id).SequenceEqual(new[]{"ppaso","supertonic"}))
            throw new InvalidDataException("모델 목록을 확인하세요.");
        return list;
    }

    static ModelInfo? Current(string id)=>Preferences.InstalledModel(id,Preferences.ModelRoot(id))?.Info;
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

    static async Task CopyVerified(Stream input,string path,string hash,long size,Action<int> advance,CancellationToken ct)
    {
        await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer=new byte[81920];
        long length=0;
        while (true)
        {
            int n=await input.ReadAsync(buffer,ct);
            if (n==0) break;
            length+=n;
            Require(length<=size,"모델 또는 설치 파일 크기 초과");
            digest.AppendData(buffer,0,n);
            await output.WriteAsync(buffer.AsMemory(0,n),ct);
            advance(n);
        }
        Require(length==size && Convert.ToHexString(digest.GetHashAndReset())==hash,
            "파일 검증 실패 · "+Path.GetFileName(path));
    }

    // Only read pinned model data. Never load the previous installation's code or trust its hashes.
    static async Task ImportFiles(string previous,ModelInfo model,string target,Action<int> advance,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string app=Path.TrimEndingDirectorySeparator(Path.GetFullPath(previous));
        Require(!app.Equals(Path.TrimEndingDirectorySeparator(App),StringComparison.OrdinalIgnoreCase),
            "현재 폴더 대신 이전 DK TTS Engine 폴더를 선택하세요.");
        Require(!app.StartsWith(@"\\",StringComparison.Ordinal) &&
            new DriveInfo(Path.GetPathRoot(app)!).DriveType!=DriveType.Network && model.Valid(),"로컬 설치 폴더와 모델 정보를 확인하세요.");
        static void Check(string path)
        {
            Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint),"링크된 폴더나 파일은 가져올 수 없습니다.");
        }
        string root=Path.Combine(app,"downloads",model.Id);
        try
        {
            for (var dir=new DirectoryInfo(root);dir!=null;dir=dir.Parent) Check(dir.FullName);
            string pointer=Path.Combine(root,"active");
            Check(pointer);
            Require(new FileInfo(pointer).Length<=128,"기존 모델의 활성 버전 정보를 확인하세요.");
            string value=await File.ReadAllTextAsync(pointer,token);
            Require(Guid.TryParseExact(value,"N",out var id),"기존 모델의 활성 버전 정보를 확인하세요.");
            string folder=Path.Combine(root,id.ToString("N"));
            Check(folder);
            foreach (string part in model.Id=="ppaso" ? new[]{"ppaso","local","model","onnx"} : new[]{"model"})
            {
                folder=Path.Combine(folder,part);
                Check(folder);
            }
            Directory.CreateDirectory(target);
            foreach (var f in model.Files)
            {
                token.ThrowIfCancellationRequested();
                string name=Path.GetFileName(f.Name),source=Path.Combine(folder,name);
                Check(source);
                await using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,81920,true);
                Require(input.Length==f.Size,"모델 크기가 다릅니다. 업데이트 확인 후 다시 시도하세요.");
                await CopyVerified(input,Path.Combine(target,name),f.Hash,f.Size,advance,token);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("선택한 모델을 찾지 못했습니다. 이전 프로그램의 downloads가 있는 폴더를 선택하세요.");
        }
    }

    public static bool CanResume(ModelInfo model)
    {
        string root=Preferences.ModelRoot(model.Id);
        return model.Files.Any(f=>ModelDownload.HasData(root,f.Hash)) ||
            model.Id=="ppaso" && PpasoRuntime.HasPending(root);
    }

    public static Task InstallAsync(ModelInfo model,IProgress<(long Done,long Total)> progress,IProgress<string> state,
        CancellationToken token,string? previous=null)
        => Task.Run(()=>InstallCore(model,progress,state,token,previous),token);

    // Called under install.lock. Only our marked, unfinished slots are disposable.
    static void RecoverInterrupted(string root)
    {
        string pointer=Path.Combine(root,"active");
        string? active=null;
        if (Path.Exists(pointer))
        {
            var file=new FileInfo(pointer);
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length>128 ||
                !Guid.TryParseExact(File.ReadAllText(pointer),"N",out var id)) return;
            active=id.ToString("N");
        }
        foreach (var stage in new DirectoryInfo(root).EnumerateDirectories())
        {
            try
            {
                if (!Guid.TryParseExact(stage.Name,"N",out _) ||
                    stage.Name.Equals(active,StringComparison.OrdinalIgnoreCase) ||
                    stage.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                string path=stage.FullName;
                var marker=new FileInfo(Path.Combine(path,".dk-installing"));
                if (!marker.Exists || marker.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    marker.Length!=32 || File.ReadAllText(marker.FullName)!=stage.Name ||
                    Path.Exists(Path.Combine(path,"installed.json"))) continue;
                stage.Delete(true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A locked old download must not block installation into a new slot.
            }
        }
    }

    static async Task InstallCore(ModelInfo model,IProgress<(long Done,long Total)> progress,IProgress<string> state,
        CancellationToken token,string? previous)
    {
        string root=Preferences.ModelRoot(model.Id);
        Directory.CreateDirectory(root);
        foreach (var path in new[]{Path.Combine(App,"downloads"),root})
            Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint),"모델 폴더에 링크를 사용할 수 없습니다.");
        using var gate=new FileStream(Path.Combine(root,"install.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        Require((Current(model.Id)?.Version??0)<=model.Version,"최신 버전을 다시 확인하세요.");
        RecoverInterrupted(root);
        bool ppaso=model.Id=="ppaso";
        long done=0,total=model.Bytes+(ppaso ? 24_295_328 : 0);
        void Advance(int n) { done+=n; progress.Report((done,total)); }
        var downloads=new ModelDownload(Client,root,state);
        async Task Download(string url,string path,string hash,long size)
        {
            long start=done;
            await downloads.Fetch(url,path,hash,size,received=>{
                done=start+received;
                progress.Report((done,total));
            },token);
        }

        string slot=Guid.NewGuid().ToString("N"),stage=Path.Combine(root,slot);
        string marker=Path.Combine(stage,".dk-installing");
        string temp=Path.Combine(stage,"active.tmp"), active=Path.Combine(root,"active");
        Directory.CreateDirectory(stage);
        bool committed=false;
        try
        {
            File.WriteAllText(marker,slot);
            string imported=Path.Combine(stage,"verified");
            if (previous!=null) await ImportFiles(previous,model,imported,Advance,token);
            if (ppaso) await PpasoRuntime.PrepareAsync(App,stage,Download,token);
            string folder=Path.Combine(stage,ppaso ? @"ppaso\local\model" : "model");
            Directory.CreateDirectory(folder);
            foreach (var f in model.Files)
            {
                token.ThrowIfCancellationRequested();
                string path=Path.Combine(folder,f.Name);
                if (previous==null) await Download($"{model.Source}/resolve/{model.Revision}/{f.Name}",path,f.Hash,f.Size);
                else File.Move(Path.Combine(imported,Path.GetFileName(f.Name)),path);
            }
            if (previous!=null) Directory.Delete(imported);
            if (ppaso)
                File.AppendAllLines(Path.Combine(stage,"ppaso","model.sha256"),model.Files.Select(f=>$"{f.Hash}  {f.Name}"));
            await ProbeAsync(model.Id,slot,token);
            File.WriteAllBytes(Path.Combine(stage,"installed.json"),JsonSerializer.SerializeToUtf8Bytes(model));
            File.WriteAllText(temp,slot);
            token.ThrowIfCancellationRequested();
            File.Move(temp,active,true);
            committed=true;
            try { File.Delete(marker); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            downloads.Complete(model.Files.Select(f=>f.Hash));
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
