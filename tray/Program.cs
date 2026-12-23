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
                await form.StartEngine(startup:true);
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
            start.ArgumentList.Add(options.EngineFor(mode));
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

    static void SetLogin(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        const string name = "DK TTS Engine";
        if (enabled) key.SetValue(name,"\"" + Environment.ProcessPath + "\" --background");
        else key.DeleteValue(name,false);
    }

    // The CLI can change the active model and listener independently of saved preferences.
    sealed record Live(string? engine,int? threads,int? speaker,int? httpPort,
        string? httpEngine,int? httpThreads,int? httpSpeaker,string? version,string? edition);

    static Live? CheckStatus(string status)
    {
        var live = status=="" ? null : JsonSerializer.Deserialize<Live>(status)
            ?? throw new InvalidDataException("상주 엔진 상태를 읽지 못했습니다.");
        if (live!=null) ProductBuild.CheckResident(live.version,live.edition);
        return live;
    }

    static (Preferences Model,Preferences? Listener) LiveOptions(Preferences previous,Live? live)
    {
        var model=previous with {
            Engine=live?.engine ?? previous.Engine, Threads=live?.threads ?? previous.Threads,
            Speaker=live?.speaker ?? previous.Speaker
        };
        var listener=live?.httpPort is int port ? model with {
            Port=port, CloudOnly=live.httpEngine==Preferences.CloudEngine,
            Engine=live.httpEngine is null or Preferences.CloudEngine ? model.Engine : live.httpEngine,
            Threads=live.httpThreads ?? model.Threads,
            Speaker=live.httpSpeaker ?? model.Speaker
        } : null;
        return (model,listener);
    }

    internal static Task<string> Restart(Preferences saved) =>
        RestartCore(saved,(mode,prefs)=>Run(mode,prefs==null,prefs));

    internal static async Task<string> RestartCore(Preferences saved,Func<string,Preferences?,Task<string>> execute)
    {
        var live=CheckStatus(await execute("status",null));
        var (_,listener)=LiveOptions(saved,live);
        if (live!=null) await execute("stop",null);
        if (listener!=null) return await execute("http",listener);
        return saved.CloudOnly ? "" : await execute("start",saved);
    }

    public static Task<string> Save(Preferences previous, Preferences next,bool startWeb=false,bool automatic=false) =>
        SaveCore(previous,next,Preferences.Root,(mode,prefs)=>Run(mode,prefs==null,prefs),SetLogin,startWeb,automatic);

    internal static async Task<string> SaveCore(Preferences previous, Preferences next,string root,
        Func<string,Preferences?,Task<string>> execute,Action<bool> login,bool startWeb,bool automatic)
    {
        next.Validate();
        // Reject a stale dialog before changing the running model or HTTP listener.
        // Save checks again under the cross-session lock before replacing the file.
        if (Preferences.Load(root)!=previous)
            throw new IOException("다른 세션에서 설정이 변경됐습니다. 트레이 앱을 다시 열어 주세요.");
        var status = await execute("status",null);
        var live=CheckStatus(status);
        if (!startWeb && !automatic && next.OnlyServicesChanged(previous))
        {
            // A service-only save must also move an existing startup entry to this installation.
            next.Save(root,previous);
            try { if (next.RunAtLogin) login(true); }
            catch (Exception original)
            {
                try { previous.Save(root,next); }
                catch (Exception restore)
                { throw new IOException("자동 시작 경로 변경 및 이전 설정 복구 실패",new AggregateException(original,restore)); }
                throw;
            }
            return "";
        }
        var (model,listener)=LiveOptions(previous,live);
        bool resetWeb=listener!=null && !automatic && (listener.Port!=next.Port || previous.Https!=next.Https);
        bool useWeb=listener!=null || startWeb;
        if (resetWeb) await execute("http-stop",null);
        bool committed=false, opened=false;
        try
        {
            var target=automatic && listener!=null ? next with { Port=listener.Port,CloudOnly=listener.CloudOnly } : next;
            // The resident reads the endpoint from the settings file when binding.
            if (useWeb && previous.Https!=next.Https)
            {
                next.Save(root,previous);
                committed=true;
            }
            // Saving cloud settings with the server off must not load a local voice or start HTTP.
            var state=useWeb ? await execute("http",target) :
                target.CloudOnly ? status : await execute("start",target);
            opened=useWeb && (listener==null || resetWeb);
            if (!committed) next.Save(root,previous);
            committed=true;
            // An explicit save also moves an existing startup entry to this installation.
            if (!automatic && (next.RunAtLogin || previous.RunAtLogin)) login(next.RunAtLogin);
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
            if (live==null)
            {
                if (useWeb || !next.CloudOnly) await Restore("stop",null);
            }
            else if (useWeb || !next.CloudOnly)
            {
                if (opened) await Restore("http-stop",null);
                // A failed port rebind must not prevent recovery of the selected voice.
                bool restored=listener!=null && await Restore("http",listener);
                if (live.engine!=null && (!restored || listener!.Engine!=model.Engine ||
                    listener.Threads!=model.Threads || listener.Speaker!=model.Speaker ||
                    (listener.CloudOnly && !next.CloudOnly)))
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
