using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        using var show = new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\DK-TTS-Tray-Show",out bool first);
        if (!first) { show.Set(); return; }
        try
        {
            using var form = new SettingsForm();
            using var timer = new System.Windows.Forms.Timer { Interval=500 };
            timer.Tick += (_,_) => { if (show.WaitOne(0)) form.OpenSettings(); };
            timer.Start();
            form.Shown += async (_,_) =>
            {
                if (args.Contains("--background")) form.Hide();
                await form.StartEngine();
            };
            Application.Run(form);
        }
        catch (Exception e) { MessageBox.Show(e.Message,"DK TTS Engine",MessageBoxButtons.OK,MessageBoxIcon.Error); }
    }
}

static class Controller
{
    static string Executable()
    {
        string folder = Path.GetDirectoryName(typeof(Controller).Assembly.Location)!;
        string local = Path.Combine(folder,"DK-TTS-Engine.exe");
        if (File.Exists(local)) return local;
        var dir = new DirectoryInfo(folder);
        if (dir.Name=="tray" && dir.Parent?.Name=="publish")
            return Path.Combine(dir.Parent.FullName,"full","DK-TTS-Engine.exe");
        throw new FileNotFoundException("같은 폴더에 DK-TTS-Engine.exe가 필요합니다.");
    }

    public static Task<string> Preview(string text,string? output) => Run("render",text:text,outputPath:output);

    public static async Task<string> Run(string mode, bool optional=false, Preferences? options=null,
        string? text=null,string? outputPath=null)
    {
        var start = new ProcessStartInfo(Executable()) {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true,
            StandardOutputEncoding=Encoding.UTF8, StandardErrorEncoding=Encoding.UTF8
        };
        start.ArgumentList.Add("--mode");
        start.ArgumentList.Add(mode);
        if (text!=null)
        {
            start.ArgumentList.Add("--text");
            start.ArgumentList.Add(text);
            start.ArgumentList.Add(outputPath==null ? "--play" : "--output");
            if (outputPath!=null) start.ArgumentList.Add(outputPath);
        }
        if (options!=null)
        {
            start.ArgumentList.Add("--engine");
            start.ArgumentList.Add(options.Engine);
            start.ArgumentList.Add("--threads");
            start.ArgumentList.Add(options.Threads.ToString());
            start.ArgumentList.Add("--speaker");
            start.ArgumentList.Add(options.Speaker.ToString());
            if (mode=="http")
            {
                start.ArgumentList.Add("--port");
                start.ArgumentList.Add(options.Port.ToString());
            }
        }
        using var process = Process.Start(start) ?? throw new IOException("엔진 실행 실패");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode!=0)
        {
            if (optional && (await error).Contains("실행 중인 상주 엔진이 없습니다")) return "";
            string message=(await error).Trim();
            throw new IOException(message.Length==0 ? $"엔진 명령 {mode} 실패 (종료 코드 {process.ExitCode})" : message);
        }
        return (await output).Trim();
    }

    public static async Task<string> Apply(Preferences options, bool resetWeb)
    {
        if (resetWeb) await Run("http-stop",true);
        return await Run(options.HttpEnabled ? "http" : "start",options:options);
    }

    static void SetLogin(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        const string name = "DK TTS Engine";
        if (enabled) key.SetValue(name,"\"" + Environment.ProcessPath + "\" --background");
        else key.DeleteValue(name,false);
    }

    // The CLI can change the active model and listener independently of settings.json.
    sealed record Live(string? engine,int? threads,int? speaker,int? httpPort,
        string? httpEngine,int? httpThreads,int? httpSpeaker);

    public static Task<string> Save(Preferences previous, Preferences next) =>
        SaveCore(previous,next,Preferences.Root,(mode,prefs)=>Run(mode,prefs==null,prefs),SetLogin);

    internal static async Task<string> SaveCore(Preferences previous, Preferences next,string root,
        Func<string,Preferences?,Task<string>> execute,Action<bool> login)
    {
        bool resetWeb = previous.HttpEnabled!=next.HttpEnabled ||
            next.HttpEnabled && (previous.Port!=next.Port || previous.Engine!=next.Engine ||
                previous.Speaker!=next.Speaker || previous.Threads!=next.Threads);
        next.Validate();
        // Reject a stale dialog before changing the running model or HTTP listener.
        // Save checks again under the cross-session lock before replacing the file.
        if (Preferences.Load(root)!=previous)
            throw new IOException("다른 세션에서 설정이 변경됐습니다. 트레이 앱을 다시 열어 주세요.");
        var status = await execute("status",null);
        var live = status=="" ? null : JsonSerializer.Deserialize<Live>(status)
            ?? throw new InvalidDataException("상주 엔진 상태를 읽지 못했습니다.");
        var model=previous with {
            Engine=live?.engine ?? previous.Engine, Threads=live?.threads ?? previous.Threads,
            Speaker=live?.speaker ?? previous.Speaker
        };
        var listener=live?.httpPort is int port ? model with {
            Port=port, Engine=live.httpEngine ?? model.Engine, Threads=live.httpThreads ?? model.Threads,
            Speaker=live.httpSpeaker ?? model.Speaker
        } : null;
        if (resetWeb && listener!=null) await execute("http-stop",null);
        bool committed=false, opened=false;
        try
        {
            var state=await execute(next.HttpEnabled ? "http" : "start",next);
            opened=next.HttpEnabled && (listener==null || resetWeb);
            next.Save(root,previous);
            committed=true;
            // An explicit save also moves an existing startup entry to this installation.
            if (next.RunAtLogin || previous.RunAtLogin) login(next.RunAtLogin);
            return state;
        }
        catch (Exception original)
        {
            var errors=new List<string>();
            if (committed)
            {
                try { previous.Save(root,next); }
                catch (Exception e) { errors.Add(e.Message); }
            }
            async Task<bool> Restore(string mode,Preferences? options)
            {
                try { await execute(mode,options); return true; }
                catch (Exception e) { errors.Add(e.Message); return false; }
            }
            if (live==null) await Restore("stop",null);
            else
            {
                if (opened) await Restore("http-stop",null);
                // A failed port rebind must not prevent recovery of the selected voice.
                if (!resetWeb || listener==null || !await Restore("http",listener) ||
                    listener.Engine!=model.Engine || listener.Threads!=model.Threads || listener.Speaker!=model.Speaker)
                    await Restore("start",model);
            }
            if (errors.Count!=0)
                throw new IOException($"{original.Message} 이전 설정 복구 실패 ({string.Join(", ",errors)})",original);
            throw;
        }
    }

    public static async Task<string[]> Voices()
        => JsonSerializer.Deserialize<string[]>(await Run("voices")) ?? [];
}
