using System.Diagnostics;
using System.Text.RegularExpressions;

internal static class CodexProbe
{
    internal const string Filter="Codex CLI|codex.exe;codex-x86_64-pc-windows-msvc.exe";
    static readonly string[] Names=["codex.exe","codex-x86_64-pc-windows-msvc.exe"];
    internal static bool LocalPath(string file) => file.Length>=3 && char.IsAsciiLetter(file[0]) &&
        file[1]==':' && Path.IsPathFullyQualified(file) && !file.Any(char.IsControl) &&
        !file.Any(c=>char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format) &&
        Names.Contains(Path.GetFileName(file),StringComparer.OrdinalIgnoreCase);
    internal static bool Valid(string file) => LocalPath(file) && File.Exists(file);

    internal static string Find(string? paths)
    {
        foreach (var dir in (paths??"").Split(';',StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in Names)
            {
                var file=Path.Combine(dir.Trim().Trim('"'),name);
                if (Valid(file)) return file;
            }
        }
        return "";
    }

    static async Task<(int Code,string Output)> Run(string file,string[] args)
    {
        var start=new ProcessStartInfo(file) { UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            WorkingDirectory=Path.GetDirectoryName(file)! };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        static async Task<string> Output(StreamReader stdout,bool version,CancellationToken ct)
        {
            if (!version)
            {
                await stdout.BaseStream.CopyToAsync(Stream.Null,ct);
                return "";
            }
            var buffer=new char[257];
            int read=await stdout.ReadBlockAsync(buffer.AsMemory(),ct);
            if (read==buffer.Length) throw new InvalidDataException();
            return new string(buffer,0,read);
        }
        using var child=Process.Start(start) ?? throw new InvalidOperationException();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        child.StandardInput.Close();
        try
        {
            var output=Output(child.StandardOutput,args[0]=="--version",timeout.Token);
            var errors=child.StandardError.BaseStream.CopyToAsync(Stream.Null,timeout.Token);
            await output.WaitAsync(timeout.Token);
            await errors.WaitAsync(timeout.Token);
            await child.WaitForExitAsync(timeout.Token);
            return (child.ExitCode,await output);
        }
        catch
        {
            CodexRewrite.Stop(child);
            throw;
        }
    }

    internal static async Task<string> Check(string file,Func<string,string[],Task<(int Code,string Output)>>? run=null)
    {
        if (!Valid(file)) return "공식 Codex CLI 실행 파일을 선택하세요.";
        run??=Run;
        var version=await run(file,["--version"]);
        var match=Regex.Match(version.Output.Trim(),@"\Acodex-cli ([0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6})(?:-[\w.-]{1,40})?\z");
        if (version.Code!=0 || !match.Success) return "Codex CLI 버전을 확인할 수 없습니다.";
        var auth=await run(file,["login","status"]);
        return match.Groups[1].Value+(auth.Code==0?" · 로그인 정보 있음":" · 로그인 확인 불가");
    }

    public static void Tests()
    {
        var dir=Directory.CreateTempSubdirectory();
        var file=Path.Combine(dir.FullName,"codex.exe");
        try
        {
            File.WriteAllText(file,"");
            if (Find(".;"+dir.FullName)!=file || Valid("codex.exe")) throw new Exception("CLI path");
            var official=Path.Combine(dir.FullName,Names[1]);
            File.Move(file,official);
            try
            {
                if (Find(dir.FullName)!=official || Valid(file) || LocalPath(official+".exe") ||
                    CodexRewrite.Resolve(file,file,dir.FullName)!=official) throw new Exception("CLI rediscovery");
            }
            finally { File.Move(official,file); }
            foreach (int code in new[]{0,1,2})
            {
                var calls=new List<string>();
                var result=Check(file,(path,args)=>{
                    calls.Add(string.Join(" ",args));
                    return Task.FromResult(calls.Count==1 ? (0,code==2?"private":"codex-cli 1.2.3") : (code,"private"));
                }).GetAwaiter().GetResult();
                if (string.Join("/",calls)!=(code==2?"--version":"--version/login status") || result.Contains("private")
                    || !result.Contains(code==0?"정보 있음":code==1?"확인 불가":"버전")) throw new Exception("CLI probe");
            }
        }
        finally { File.Delete(file);dir.Delete(); }
    }
}

internal sealed class CodexPanel : TableLayoutPanel
{
    internal CodexPanel()
    {
        AutoSize=true;
        Dock=DockStyle.Top;
        ColumnCount=1;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        var path=new TextBox { ReadOnly=true,Dock=DockStyle.Top,AccessibleName="Codex CLI 경로",
            Text=CodexRewrite.PathChoice };
        var select=new Button { AutoSize=true,Text="파일 선택" };
        var check=new Button { AutoSize=true,Text="버전·로그인 확인",Enabled=CodexProbe.Valid(path.Text) };
        var status=new Label { AutoSize=true,Text=check.Enabled ? "확인 전" : "로컬 Codex CLI 실행 파일을 선택하세요." };
        var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top };
        row.Controls.AddRange([select,check]);
        Controls.Add(new Label { AutoSize=true,Text="Codex CLI · 시험 재생·합성 창의 문장 가공에 사용\n공식 실행 파일을 선택한 뒤 문장 가공 창에서 경로를 저장하세요." });
        Controls.Add(path);
        Controls.Add(row);
        Controls.Add(status);
        VisibleChanged+=(_,_)=>{
            if (!Visible || !select.Enabled) return;
            string current=CodexRewrite.PathChoice;
            if (path.Text==current && check.Enabled==CodexProbe.Valid(current)) return;
            path.Text=current;
            check.Enabled=CodexProbe.Valid(path.Text);
            status.Text=check.Enabled ? "확인 전" : "로컬 Codex CLI 실행 파일을 선택하세요.";
        };
        select.Click+=(_,_)=>{
            using var dialog=new OpenFileDialog { Filter=CodexProbe.Filter,RestoreDirectory=true };
            if (dialog.ShowDialog(this)!=DialogResult.OK) return;
            path.Text=dialog.FileName;
            check.Enabled=CodexProbe.Valid(path.Text);
            if (check.Enabled) CodexRewrite.PathChoice=path.Text;
            status.Text=check.Enabled?"확인 전":"로컬 Codex CLI 실행 파일을 선택하세요.";
        };
        check.Click+=async (_,_)=>{
            check.Enabled=select.Enabled=false;
            status.Text="확인 중…";
            string result;
            try { result=await CodexProbe.Check(path.Text); }
            catch (OperationCanceledException) { result="확인 시간 초과"; }
            catch (Exception) { result="실행 경로와 권한을 확인하세요."; }
            if (IsDisposed || Disposing) return;
            status.Text=result;
            select.Enabled=true;
            check.Enabled=CodexProbe.Valid(path.Text);
        };
    }
}
