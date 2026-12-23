using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

internal static class PpasoRuntime
{
    // Keep these three customer-supplied inputs in sync with customer/Install.ps1.
    static readonly (string Url, string Hash, long Size)[] Inputs =
    [
        ("https://www.python.org/ftp/python/3.12.1/python-3.12.1-embed-amd64.zip",
         "7A77C7471F5CEEE88831A29B9460EDDD784ADF31B0230F188149EF0C588642D1", 11061655),
        ("https://files.pythonhosted.org/packages/d1/71/b1ce51834c21020d189332979d38ba7350eb6cd7ca8c8ec424a663b0ca6f/numpy-2.5.5-cp312-cp312-win_amd64.whl",
         "919EB420662B0B4BA34889DF503F3D5329775B0C1D5F7E5F5AF4FBA8315B1E30", 12580189),
        ("https://files.pythonhosted.org/packages/30/60/0e898750bf06b23bb2b270cd6273c5820254b6f6c453459ff5ef4a04ac13/python_mecab_ko-1.3.7-cp312-cp312-win_amd64.whl",
         "3387906E66109989603B877899D1AE3A0132795C9C73AD91A5E7C4C077177351", 653484)
    ];

    internal static bool HasPending(string root)=>Inputs.Any(input=>ModelDownload.HasData(root,input.Hash));

    public static async Task PrepareAsync(string app, string stage,
        Func<string,string,string,long,Task> download, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CheckRuntime();
        string source=Path.GetFullPath(Path.Combine(app,"ppaso"));
        stage=Path.GetFullPath(stage);
        string target=Path.Combine(stage,"ppaso");
        string python=Path.Combine(target,@"local\python");
        string site=Path.Combine(target,@"local\env\Lib\site-packages");
        string weights=Path.Combine(source,@"local\model\onnx");
        if (target.StartsWith(source+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) ||
            Path.Exists(target))
            throw new IOException("Ppaso 준비용 새 폴더가 필요합니다.");
        CheckPath(Path.GetFullPath(app));
        CheckPath(Directory.CreateDirectory(stage).FullName);
        await Task.Run(() => CopySupport(source,target,weights,token),token).ConfigureAwait(false);
        Directory.CreateDirectory(Path.Combine(target,@"local\model\onnx"));

        foreach (var input in Inputs)
        {
            token.ThrowIfCancellationRequested();
            string archive=Path.Combine(stage,Path.GetFileName(input.Url));
            if (Path.Exists(archive)) throw new IOException("준비 폴더에 같은 이름의 파일이 있습니다.");
            await download(input.Url,archive,input.Hash,input.Size).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            CheckPath(archive);
            bool embedded=input.Url.EndsWith(".zip",StringComparison.Ordinal);
            await ExtractAsync(archive,embedded ? python : site,embedded,token).ConfigureAwait(false);
            File.Delete(archive);
        }
        await File.AppendAllTextAsync(Path.Combine(python,"python312._pth"),
            "../env/Lib/site-packages"+Environment.NewLine,token).ConfigureAwait(false);
    }

    static void CheckRuntime()
    {
        if (RuntimeInformation.ProcessArchitecture!=Architecture.X64)
            throw new PlatformNotSupportedException("Ppaso는 Windows x64 환경이 필요합니다.");
        foreach (string name in new[] {"msvcp140","msvcp140_1","vcruntime140","vcruntime140_1"})
        {
            string file=Path.Combine(Environment.SystemDirectory,name+".dll");
            var v=File.Exists(file) ? FileVersionInfo.GetVersionInfo(file) : null;
            if (v==null || new Version(v.FileMajorPart,v.FileMinorPart,v.FileBuildPart,v.FilePrivatePart)
                < new Version(14,40,33810,0))
                throw new IOException($"Microsoft VC v14 x64 런타임 14.40.33810.0 이상이 필요합니다. ({name}.dll)");
        }
    }

    static void CheckPath(string path)
    {
        if ((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Ppaso 준비 경로에는 링크를 사용할 수 없습니다.");
    }

    static void CopySupport(string source,string target,string weights,CancellationToken token)
    {
        CheckPath(source);
        CheckPath(Directory.CreateDirectory(target).FullName);
        foreach (string path in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            CheckPath(path);
            if (path.Equals(weights,StringComparison.OrdinalIgnoreCase)) continue;
            string dest=Path.Combine(target,Path.GetFileName(path));
            if (Directory.Exists(path)) CopySupport(path,dest,weights,token);
            else File.Copy(path,dest,false);
        }
    }

    static async Task ExtractAsync(string archive,string root,bool embedded,CancellationToken token)
    {
        const string prefix="python_mecab_ko-1.3.7.data/platlib/";
        using var zip=ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Name.Length==0) continue;
            if (embedded && entry.Name.StartsWith("vcruntime140",StringComparison.OrdinalIgnoreCase)
                && entry.Name.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)) continue;
            string relative=entry.FullName;
            if (relative.StartsWith(prefix,StringComparison.Ordinal)) relative=relative[prefix.Length..];
            string dest=Path.GetFullPath(Path.Combine(root,relative));
            if (Path.IsPathRooted(relative) || relative.Contains(':') ||
                !dest.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("압축 파일의 경로가 올바르지 않습니다.");
            CheckPath(Directory.CreateDirectory(Path.GetDirectoryName(dest)!).FullName);
            using var input=entry.Open();
            using var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
            await input.CopyToAsync(output,token).ConfigureAwait(false);
        }
    }
}
