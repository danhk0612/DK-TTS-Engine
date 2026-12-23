using System.Text.Json;

sealed class SettingsForm : Form
{
    static readonly Color Ink = Color.FromArgb(25,42,62);
    static readonly Color Muted = Color.FromArgb(77,96,116);
    static readonly Color Accent = Color.FromArgb(0,106,102);
    static readonly string[] Engines = Preferences.Engines;
    readonly NotifyIcon tray;
    readonly Label state, note, level;
    readonly Button save, manage, trial, server;
    readonly System.Windows.Forms.Timer liveTimer=new(){ Interval=300 };
    bool serving;
    readonly LinkLabel undo;
    readonly Label speedRange;
    readonly Dictionary<string,(int Speaker,decimal Speed)> edits=new();
    string? editingEngine;
    bool updating;
    Preferences? draft;
    readonly ComboBox engine, voice, output, threads;
    readonly NumericUpDown speed, port;
    readonly TrackBar volume;
    readonly CheckBox cache, login, web;
    Preferences saved;
    string[] windows = [];
    bool busy, exiting;

    static Icon Logo(int size)
    {
        using var stream=typeof(SettingsForm).Assembly.GetManifestResourceStream("DK-TTS.ico")!;
        return new Icon(stream,size,size);
    }

    public SettingsForm() : this(Preferences.Load(Preferences.Root)) { }

    internal SettingsForm(Preferences initial)
    {
        saved=initial;
        SuspendLayout();
        Text="DK TTS Engine";
        Icon=Logo(32);
        using var largeIcon=Logo(96);
        var logo=largeIcon.ToBitmap();
        var smallIcon=Logo(SystemInformation.SmallIconSize.Width);
        StartPosition=FormStartPosition.CenterScreen;
        AutoScaleDimensions=new SizeF(96,96);
        AutoScaleMode=AutoScaleMode.Dpi;
        Font=new Font("Malgun Gothic",10);
        ForeColor=Ink;
        BackColor=Color.FromArgb(242,246,249);
        FormBorderStyle=FormBorderStyle.FixedSingle;
        MaximizeBox=false;
        ClientSize=new Size(534,641);
        T Put<T>(Control parent,T item,int x,int y,int w,int h) where T:Control
        {
            item.SetBounds(x,y,w,h);
            parent.Controls.Add(item);
            return item;
        }
        Label Caption(Control parent,string text,int x,int y,int width, bool bold=false) =>
            Put(parent,new Label{Text=text,ForeColor=bold?Accent:Muted,Font=bold?new Font(Font,FontStyle.Bold):Font,
                TextAlign=ContentAlignment.MiddleLeft},x,y,width,26);
        ComboBox Choice(Control parent,string name,int x,int y,int w) =>
            Put(parent,new ComboBox{Name=name,AccessibleName=name,DropDownStyle=ComboBoxStyle.DropDownList},x,y,w,30);
        CheckBox Toggle(Control parent,string text,int x,int y,int w,bool value) =>
            Put(parent,new CheckBox{Text=text,Checked=value},x,y,w,28);
        Button ActionButton(string text,int x,int w,bool primary) =>
            Put(this,new Button{Text=text,FlatStyle=FlatStyle.Flat,FlatAppearance={BorderSize=0},
                BackColor=primary?Accent:Color.White, ForeColor=primary?Color.White:Ink,Cursor=Cursors.Hand},x,582,w,39);

        var header=Put(this,new Panel{BackColor=Ink},0,0,534,78);
        Put(header,new PictureBox{Image=logo,SizeMode=PictureBoxSizeMode.Zoom},23,18,42,42);
        Put(header,new Label{Text=Text,ForeColor=Color.White,Font=new Font("Segoe UI",16,FontStyle.Bold)},76,8,225,35);
        Put(header,new Label{Text=$"{(Preferences.Edition=="Download" ? "모델 선택형" : Preferences.Edition)}  ·  v{ProductBuild.Version}",ForeColor=Color.FromArgb(181,200,216),
            Font=new Font("Segoe UI",9)},78,44,226,23);
        state=Put(header,new Label{Text="엔진 준비 중",ForeColor=Color.FromArgb(129,238,212),
            TextAlign=ContentAlignment.MiddleRight},305,21,205,36);

        var speech=Put(this,new Panel{BackColor=Color.White},20,95,494,196);
        Caption(speech,"음성 합성",18,10,160,true);
        if (Preferences.Edition=="Download")
        {
            var models=Put(speech,new Button { Text="모델 관리", Name="models", ForeColor=Accent,
                BackColor=Color.White, FlatStyle=FlatStyle.Flat },350,7,124,32);
            models.Click+=(_,_)=>{
                if (busy) return;
                try
                {
                    using var dialog=new ModelsForm();
                    dialog.ShowDialog(this);
                    UpdateNotice();
                }
                catch (Exception error) { MessageBox.Show(this,error.Message,"모델 관리"); }
            };
        }
        Caption(speech,"엔진",18,44,185);
        Caption(speech,"화자",248,44,210);
        engine=Choice(speech,"엔진",18,72,210);
        foreach (var name in Engines)
            engine.Items.Add(EngineSpec.For(name).Label);
        voice=Choice(speech,"화자",248,72,226);
        Caption(speech,"속도 배율",18,112,84);
        speedRange=Caption(speech,"",104,112,124);
        speedRange.TextAlign=ContentAlignment.MiddleRight;
        Caption(speech,"CPU 스레드",248,112,210);
        speed=Put(speech,new NumericUpDown{AccessibleName="속도 배율",DecimalPlaces=2,
            Minimum=0.5m,Maximum=2,Increment=0.05m,Value=(decimal)saved.Speed},18,141,210,28);
        threads=Choice(speech,"CPU 스레드",248,141,226);
        threads.Items.AddRange(["1","2"]);
        threads.SelectedIndex=saved.Threads-1;

        var sound=Put(this,new Panel{BackColor=Color.White},20,303,494,110);
        Caption(sound,"재생 장치",18,12,139,true);
        var refresh=Put(sound,new LinkLabel{Text="새로 고침",LinkColor=Accent,
            AccessibleName="재생 장치 새로 고침",TextAlign=ContentAlignment.MiddleRight},159,12,100,26);
        Caption(sound,"음량",276,12,70,true);
        level=Caption(sound,"",414,12,63);
        level.TextAlign=ContentAlignment.MiddleRight;
        output=Choice(sound,"재생 장치",18,49,241);
        RefreshOutputs(saved.Device,WaveDevice.AllNames());
        refresh.LinkClicked+=(_,_)=>RefreshOutputs(SelectedDevice,WaveDevice.AllNames());
        volume=Put(sound,new TrackBar{AccessibleName="음량",Minimum=0,Maximum=100,TickStyle=TickStyle.None,
            Value=saved.Volume,SmallChange=1,LargeChange=10,AutoSize=false},269,48,211,35);
        volume.ValueChanged+=(_,_)=>level.Text=volume.Value+"%";
        level.Text=volume.Value+"%";

        var options=Put(this,new Panel{BackColor=Color.White},20,425,494,108);
        login=Toggle(options,"로그인할 때 자동 시작",18,15,240,saved.RunAtLogin);
        cache=Toggle(options,"전체 요청 캐시 사용",276,15,210,saved.CacheEnabled);
        web=Toggle(options,"앱 실행 시 서버 자동 시작",18,59,255,saved.HttpEnabled);
        Caption(options,"포트",276,59,55);
        port=Put(options,new NumericUpDown{AccessibleName="포트",Minimum=1024,Maximum=65535,
            Value=saved.Port},336,59,138,28);
        note=Caption(this,"",20,543,365);
        undo=Put(this,new LinkLabel{Text="변경 취소",LinkColor=Accent,
            TextAlign=ContentAlignment.MiddleRight},390,543,124,26);
        undo.LinkClicked+=(_,_)=>RestoreSaved();
        trial=ActionButton("시험 재생",20,108,false);
        manage=ActionButton("통합 설정",138,110,false);
        trial.Click+=async (_,_)=>await OpenManagement(true);
        manage.Click+=async (_,_)=>await OpenManagement(false);
        server=ActionButton("서버 시작",260,105,false);
        save=ActionButton("저장 및 적용",376,138,true);
        server.Click+=async (_,_)=>{
            if (serving) await Run(async ()=>ShowStatus(await Controller.Run("http-stop",true)));
            else await Apply(true);
        };
        liveTimer.Tick+=async (_,_)=>{
            if (busy || !Enabled) return;
            liveTimer.Stop();
            if (!serving || !save.Enabled || ReadInputs().CloudOnly!=saved.CloudOnly) return;
            var ui=ReadInputs();
            var next=saved.CloudOnly ? saved with { Device=ui.Device,Volume=ui.Volume }
                : saved with { Engine=ui.Engine, Speaker=ui.Speaker, Speed=ui.Speed,
                Threads=ui.Threads, Device=ui.Device, Volume=ui.Volume };
            if (next==saved) return;
            await Run(async ()=>{
                note.Text="서버 음성 적용 중…";
                ShowStatus(await Controller.Save(saved,next,automatic:true));
                saved=next;
            });
        };
        save.Click+=async (_,_)=>await Apply();
        engine.SelectedIndex=Array.IndexOf(Engines,saved.Engine);
        SetVoice();
        engine.SelectedIndexChanged+=(_,_)=>{ if (!updating) { SetVoice(); VoiceChanged(); } };
        foreach (var choice in new[]{voice,threads,output})
            choice.SelectedIndexChanged+=(_,_)=>VoiceChanged();
        foreach (var toggle in new[]{login,cache,web})
            toggle.CheckedChanged+=(_,_)=>UpdateNotice();
        port.ValueChanged+=(_,_)=>UpdateNotice();
        volume.ValueChanged+=(_,_)=>VoiceChanged();
        speed.ValueChanged+=(_,_)=>VoiceChanged();
        var menu=new ContextMenuStrip();
        menu.Items.Add("설정 열기",null,(_,_)=>OpenSettings());
        var startItem=menu.Items.Add("엔진 시작",null,async (_,_)=>await StartEngine());
        var restartItem=menu.Items.Add("엔진 재시작",null,async (_,_)=>await Run(async ()=>{
            ShowStatus(await Controller.Restart(saved));
        }));
        ToolStripItem exitItem;
        void UpdateMenu(object? sender,System.ComponentModel.CancelEventArgs e)
        {
            startItem.Text=saved.CloudOnly ? "클라우드 서버 시작" : "엔진 시작";
            restartItem.Text=saved.CloudOnly ? "클라우드 서버 재시작" : "엔진 재시작";
            startItem.Enabled=restartItem.Enabled=exitItem.Enabled=!busy;
        }
        menu.Items.Add("재생 중지",null,async (_,_)=>await Run(async ()=>ShowStatus(await Controller.Run("play-stop",true))));
        menu.Items.Add("대기열 비우기",null,async (_,_)=>await Run(async ()=>ShowStatus(await Controller.Run("queue-clear",true))));
        menu.Items.Add("프로그램 정보",null,(_,_)=>MessageBox.Show(this,
            $"DK TTS Engine v{ProductBuild.Version} · {Preferences.Edition} · Windows x64\n기계 생성 합성 음성\n사용 조건은 {(Preferences.Edition=="Lite" ? "저장소 README.md" : "PACKAGE.md")}를 확인하세요.",
            Text,MessageBoxButtons.OK,MessageBoxIcon.Information));
        menu.Items.Add(new ToolStripSeparator());
        exitItem=menu.Items.Add("DK TTS Engine 종료",null,async (_,_)=>await ExitEngine());
        menu.Opening+=UpdateMenu;
        tray=new NotifyIcon{Text=$"{Text} · {Preferences.Edition} · v{ProductBuild.Version}",Icon=smallIcon,ContextMenuStrip=menu,Visible=true};
        tray.DoubleClick+=(_,_)=>OpenSettings();
        FormClosing+=(_,e)=>{if (!exiting && e.CloseReason==CloseReason.UserClosing){e.Cancel=true;Hide();}};
        FormClosed+=(_,_)=>{liveTimer.Dispose();tray.Visible=false;tray.Dispose();menu.Dispose();smallIcon.Dispose();logo.Dispose();Icon?.Dispose();};
        ResizeEnd+=(_,_)=>FitScreen();
        DpiChanged+=(_,_)=>BeginInvoke(FitScreen);
        ResumeLayout(true);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitScreen();
    }

    void FitScreen()
    {
        if (IsDisposed || WindowState!=FormWindowState.Normal) return;
        FitArea(Screen.FromControl(this).WorkingArea,LogicalToDeviceUnits(new Size(534,641)));
    }

    void FitArea(Rectangle area, Size content)
    {
        // Use the monitor's usable bounds rather than the full desktop.
        AutoScrollPosition=Point.Empty;
        AutoScrollMinSize=Size.Empty;
        AutoScroll=false;
        var desired=SizeFromClientSize(content);
        if (desired.Height>area.Height) desired.Width+=SystemInformation.VerticalScrollBarWidth;
        Size=new Size(Math.Min(desired.Width,area.Width),Math.Min(desired.Height,area.Height));
        if (ClientSize.Width<content.Width || ClientSize.Height<content.Height)
        {
            AutoScroll=true;
            AutoScrollMinSize=content;
        }
        if (StartPosition!=FormStartPosition.Manual || area.IntersectsWith(Bounds))
            Location=new Point(Math.Clamp(Left,area.Left,area.Right-Width),Math.Clamp(Top,area.Top,area.Bottom-Height));
    }

    // Cloud-only startup defers Windows voice discovery until local mode is selected.
    int CurrentSpeaker(string name) => voice.SelectedIndex>=0 ? voice.SelectedIndex
        : name==saved.Engine ? saved.Speaker : 0;

    void SetVoice()
    {
        updating=true;
        if (editingEngine!=null)
            edits[editingEngine]=(CurrentSpeaker(editingEngine),speed.Value);
        string name=Engines[engine.SelectedIndex];
        editingEngine=name;
        if (!edits.TryGetValue(name,out var selection))
            selection=name==saved.Engine ? (saved.Speaker,(decimal)saved.Speed) : (0,1m);
        voice.Items.Clear();
        var spec=EngineSpec.For(name);
        if (spec.VoiceCount==1) voice.Items.Add("기본 음성");
        else if (spec.VoiceCount==null) voice.Items.AddRange(windows);
        else
            for(int i=0;i<spec.VoiceCount;i++) voice.Items.Add($"화자 {i+1}  (ID {i})");
        voice.SelectedIndex=voice.Items.Count==0 ? -1 : selection.Speaker<voice.Items.Count ? selection.Speaker : 0;
        voice.Enabled=voice.Items.Count>1;
        speed.Minimum=spec.MinSpeed;
        speed.Maximum=spec.MaxSpeed;
        speed.Value=selection.Speed;
        speedRange.Text=$"{speed.Minimum:0.00} – {speed.Maximum:0.00}×";
        threads.Enabled=spec.UsesThreads;
        updating=false;
        UpdateNotice();
    }

    void VoiceChanged()
    {
        if (updating || busy) return;
        UpdateNotice();
        liveTimer.Stop();
        if (serving && save.Enabled) liveTimer.Start();
    }

    void ShowStatus(string json)
    {
        serving=false;
        server.Text="서버 시작";
        if (json=="") { state.Text="엔진 중지됨"; return; }
        using var doc=JsonDocument.Parse(json);
        var portValue=doc.RootElement.GetProperty("httpPort");
        serving=portValue.ValueKind!=JsonValueKind.Null;
        if (serving) server.Text="서버 중지";
        bool secure=doc.RootElement.TryGetProperty("httpSecure",out var tls) && tls.ValueKind==JsonValueKind.True;
        bool cloud=doc.RootElement.TryGetProperty("httpCloudOnly",out var flag) && flag.ValueKind==JsonValueKind.True;
        state.Text=!serving ? (doc.RootElement.TryGetProperty("engine",out var name) && name.ValueKind==JsonValueKind.Null
            ? "서버 중지됨" : "●  실행 중") : (cloud ? "●  클라우드 전용  " : "●  실행 중    ")+(secure?"HTTPS ":"HTTP ")+portValue.GetInt32();
    }

    async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy=true;
        server.Enabled=trial.Enabled=manage.Enabled=save.Enabled=undo.Enabled=false;
        foreach (var panel in Controls.OfType<Panel>()) panel.Enabled=false;
        try { await action(); }
        catch (Exception e)
        {
            try { ShowStatus(await Controller.Run("status",true)); }
            catch { state.Text="상태 확인 필요"; }
            note.Text="설정을 확인하세요.";
            OpenSettings();
            MessageBox.Show(this,e.Message,Text,MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
        finally
        {
            busy=false;
            if (!IsDisposed)
            {
                trial.Enabled=manage.Enabled=true;
                UpdateNotice();
                foreach (var panel in Controls.OfType<Panel>()) panel.Enabled=true;
            }
        }
    }

    async Task RefreshVoices()
    {
        try { windows=await Controller.Voices(); }
        catch (IOException) { windows=[]; }
        if (Engines[engine.SelectedIndex]=="windows") SetVoice();
    }

    public async Task StartEngine(bool startup=false) => await Run(async () =>
    {
        state.Text="엔진 준비 중";
        if (saved.CloudOnly)
        {
            ShowStatus(!startup || saved.HttpEnabled ? await Controller.Run("http",options:saved)
                : await Controller.Run("status",true));
            return;
        }
        await RefreshVoices();
        if (!Preferences.Available(saved.Engine))
        {
            state.Text="모델 설치 필요";
            OpenSettings();
            return;
        }
        if (Preferences.Edition=="Download" && saved.Engine=="windows" && windows.Length==0)
        {
            state.Text="음성 선택 필요";
            OpenSettings();
            return;
        }
        ShowStatus(await Controller.Run(startup && saved.HttpEnabled ? "http" : "start",options:saved));
    });

    public void OpenSettings()
    {
        Show();
        WindowState=FormWindowState.Normal;
        FitScreen();
        Activate();
        if (!busy) _=Run(async ()=>{
            RefreshOutputs(SelectedDevice,WaveDevice.AllNames());
            ShowStatus(await Controller.Run("status",true));
        });
    }

    sealed record OutputChoice(string Device,string Label)
    {
        public override string ToString() => Label;
    }
    string SelectedDevice => ((OutputChoice)output.SelectedItem!).Device;

    void RefreshOutputs(string selected,string[] names)
    {
        bool previous=updating;
        updating=true;
        output.Items.Clear();
        output.Items.Add(new OutputChoice("",WaveDevice.OutputLabel("",names)));
        int index=0;
        foreach (var name in names.Where(name=>name.Length!=0).Distinct())
        {
            int added=output.Items.Add(new OutputChoice(name,WaveDevice.OutputLabel(name,names)));
            if (selected==name) index=added;
        }
        if (selected!="" && index==0)
            index=output.Items.Add(new OutputChoice(selected,WaveDevice.OutputLabel(selected,names)));
        output.SelectedIndex=index;
        updating=previous;
        UpdateNotice();
    }

    async Task OpenManagement(bool preview)
    {
        var before=ReadInputs();
        using var dialog=new ManagementForm(before,before!=saved);
        if (preview) dialog.SelectPreview();
        if (dialog.ShowDialog(this)==DialogResult.OK)
        {
            updating=true;
            try
            {
                draft=dialog.Result;
                login.Checked=draft.RunAtLogin;
                web.Checked=draft.HttpEnabled;
                port.Value=draft.Port;
                cache.Checked=draft.CacheEnabled;
            }
            finally { updating=false; }
            if (before.CloudOnly && !draft.CloudOnly) await Run(RefreshVoices);
        }
        UpdateNotice();
    }

    Preferences ReadInputs() => (draft ?? saved) with {
            Engine=Engines[engine.SelectedIndex], Speaker=CurrentSpeaker(Engines[engine.SelectedIndex]), Threads=threads.SelectedIndex+1,
            Speed=(float)speed.Value, Volume=volume.Value, Device=SelectedDevice,
            RunAtLogin=login.Checked, CacheEnabled=cache.Checked, HttpEnabled=web.Checked, Port=(int)port.Value
        };

    void UpdateNotice()
    {
        if (updating || busy || editingEngine==null) return;
        bool missing=!Preferences.Available(editingEngine);
        bool valid=!missing && voice.SelectedIndex>=0;
        var next=ReadInputs();
        bool changed=next!=saved;
        bool serviceOnly=next.OnlyServicesChanged(saved);
        save.Enabled=valid || next.CloudOnly || serviceOnly;
        server.Enabled=serving || valid || next.CloudOnly;
        undo.Visible=changed;
        undo.Enabled=changed;
        note.ForeColor=!valid || changed ? Color.FromArgb(157,74,15) : Muted;
        note.Text=next.CloudOnly ? (changed ? "클라우드 전용 · 저장 및 적용이 필요합니다."
            : !next.Eleven.HasAccess && !next.OpenAi.HasAccess
                ? "클라우드 전용 · 서비스 연결과 서버 권한을 확인하세요."
                : "클라우드 전용 · 클라우드 지정 요청만 허용합니다.")
            : serviceOnly ? "서비스·IP 설정 변경 · 저장 시 로컬 엔진은 유지됩니다."
            : missing ? "모델 관리에서 모델을 다운로드하거나 가져오세요."
            : !valid && Preferences.Edition=="Download" && Engines.Any(n=>n!="windows" && Preferences.Available(n))
                ? "Windows 음성 없음 · 설치한 엔진을 선택하세요."
            : !valid ? "Windows 한국어 음성이 없습니다."
            : changed ? "저장하지 않은 변경 사항이 있습니다." : serving ? "음성 변경은 서버에 자동 적용됩니다." : "저장된 설정과 같습니다.";
    }

    void RestoreSaved()
    {
        updating=true;
        edits.Clear();
        editingEngine=null;
        draft=null;
        engine.SelectedIndex=Array.IndexOf(Engines,saved.Engine);
        threads.SelectedIndex=saved.Threads-1;
        volume.Value=saved.Volume;
        login.Checked=saved.RunAtLogin;
        cache.Checked=saved.CacheEnabled;
        web.Checked=saved.HttpEnabled;
        port.Value=saved.Port;
        RefreshOutputs(saved.Device,WaveDevice.AllNames());
        SetVoice();
    }

    async Task Apply(bool startWeb=false) => await Run(async () =>
    {
        var next=ReadInputs();
        if (!startWeb && next.OnlyServicesChanged(saved))
        {
            await Controller.Save(saved,next);
            saved=next;
            draft=null;
            return;
        }
        if (!next.CloudOnly && voice.SelectedIndex<0) throw new IOException("사용 가능한 한국어 음성을 선택하세요.");
        note.Text="적용 중…";
        var response=await Controller.Save(saved,next,startWeb);
        saved=next;
        edits.Clear();
        draft=null;
        ShowStatus(response);
    });

    async Task ExitEngine() => await Run(async () =>
    {
        try { await Controller.Run("stop",true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            if (MessageBox.Show(this,"엔진 종료를 확인하지 못했습니다. 서버나 재생이 계속될 수 있습니다.\n트레이만 종료할까요?",
                Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
        }
        exiting=true;
        Close();
    });
}
