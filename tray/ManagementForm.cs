using System.Diagnostics;
using System.Text;
using System.Text.Json;

internal sealed class ManagementForm : Form
{
    static readonly string CachePath = Path.Combine(Preferences.Root,"cache");
    readonly Label previewState = new() { AutoSize=true, MaximumSize=new Size(470,0) };
    readonly Label cacheState = new() { AutoSize=true };
    readonly TextBox diagnostic = new() { ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Vertical,
        Dock=DockStyle.Fill,BackColor=Color.White,AccessibleName="엔진 진단" };
    readonly TextBox sentence = new() { Multiline=true,ScrollBars=ScrollBars.Vertical,Height=95,Dock=DockStyle.Fill,
        AccessibleName="시험 문장",Text="안내 말씀드립니다. 잠시 후 점검이 시작됩니다." };
    readonly TextBox words = new() { Multiline=true,ScrollBars=ScrollBars.Both,Dock=DockStyle.Fill,MinimumSize=new Size(0,76),
        AccessibleName="발음 사전",WordWrap=false };
    readonly Button play = ActionButton("시험 재생"), export = ActionButton("WAV 저장");
    readonly TabControl tabs=new() { Dock=DockStyle.Fill,Alignment=TabAlignment.Left,Multiline=true,
        SizeMode=TabSizeMode.Fixed,DrawMode=TabDrawMode.OwnerDrawFixed,ItemSize=new Size(33,130) };
    readonly TabPage preview;
    public void SelectPreview() => tabs.SelectedTab=preview;
    public Preferences Result { get; private set; }

    static Button ActionButton(string text) => new() { Text=text,AutoSize=true,Padding=new Padding(8,3,8,3) };
    static Label Hint(string text) => new() { Text=text,AutoSize=true,ForeColor=Color.FromArgb(77,96,116),
        Margin=new Padding(3,6,3,10),UseMnemonic=false };
    static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock=DockStyle.Top,AutoSize=true,Margin=Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    public ManagementForm(Preferences saved) : this(saved,false) { }

    public ManagementForm(Preferences saved,bool hasDraft)
    {
        Result=saved;
        Text="DK TTS Engine · 통합 설정";
        StartPosition=FormStartPosition.CenterParent;
        ShowInTaskbar=false;
        ShowIcon=false;
        AutoScaleDimensions=new SizeF(96,96);
        AutoScaleMode=AutoScaleMode.Dpi;
        Font=new Font("Malgun Gothic",10);
        ForeColor=Color.FromArgb(25,42,62);
        BackColor=Color.FromArgb(242,246,249);
        ClientSize=new Size(750,570);
        MinimumSize=new Size(690,525);
        Padding=new Padding(12);
        tabs.DrawItem+=(_,e)=>{
            if (e.Index<0 || e.Index>=tabs.TabCount) return;
            bool selected=tabs.SelectedIndex==e.Index;
            using var brush=new SolidBrush(selected ? Color.FromArgb(0,106,102) : BackColor);
            e.Graphics.FillRectangle(brush,e.Bounds);
            TextRenderer.DrawText(e.Graphics,tabs.TabPages[e.Index].Text,Font,e.Bounds,
                selected ? Color.White : ForeColor,TextFormatFlags.HorizontalCenter |
                TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            if (selected && tabs.Focused) e.DrawFocusRectangle();
        };
        var ok=ActionButton("확인");
        var cancel=ActionButton("취소");
        cancel.DialogResult=DialogResult.Cancel;
        CancelButton=cancel;
        var footer=Row(cancel,ok);
        footer.FlowDirection=FlowDirection.RightToLeft;
        footer.Dock=DockStyle.Bottom;
        Controls.Add(tabs);
        Controls.Add(footer);
        Controls.Add(new Label { Dock=DockStyle.Bottom,Height=34,TextAlign=ContentAlignment.MiddleCenter,
            Text="일반 설정은 메인 창에서 ‘저장 및 적용’하세요. API 키와 모델 변경은 즉시 반영됩니다." });
        // Keep both bottom rows outside the tab area.
        tabs.BringToFront();

        TabPage Page(string name,int fill,params Control[] controls)
        {
            var page=new TabPage(name) { BackColor=Color.White,Padding=new Padding(12),AutoScroll=true };
            var layout=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,RowCount=controls.Length,AutoScroll=true };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            for (int i=0;i<controls.Length;i++)
            {
                layout.RowStyles.Add(i==fill ? new RowStyle(SizeType.Percent,100) : new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(controls[i],0,i);
            }
            page.Controls.Add(layout);
            tabs.TabPages.Add(page);
            return page;
        }

        var login=new CheckBox { Text="로그인할 때 자동 시작",AutoSize=true,Checked=saved.RunAtLogin };
        var general=Page("일반",-1,Hint($"DK TTS Engine  ·  v{ProductBuild.Version}"),login,
            Hint($"선택한 엔진   {EngineSpec.For(saved.Engine).Label}   ·   속도 {saved.Speed:0.00}배"),
            Hint("엔진, 화자, 속도와 출력 장치는 메인 창에서 변경하세요."));
        if (Preferences.Edition=="Download")
        {
            var models=ActionButton("모델 관리");
            models.Click+=(_,_)=>{
                try
                {
                    using var dialog=new ModelsForm();
                    dialog.ShowDialog(this);
                }
                catch (Exception error) { Warn(error.Message); }
            };
            var layout=(TableLayoutPanel)general.Controls[0];
            layout.RowCount++;
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(models,0,layout.RowCount-1);
        }
        var services=new ServiceConnections(saved);
        var connectionPage=Page("서비스 연결",0,services);
        var cloudOnly=new CheckBox { Text="클라우드 전용 서버 · 로컬 음성 없이 시작",AutoSize=true,Checked=saved.CloudOnly };
        var web=new CheckBox { Text="앱 실행 시 서버 자동 시작",AutoSize=true,Checked=saved.HttpEnabled };
        var port=new NumericUpDown { AccessibleName="서버 포트",Minimum=1024,Maximum=65535,Value=saved.Port,Width=110 };
        var url=new TextBox { ReadOnly=true,AccessibleName="설정한 서버 주소",Width=300 };
        var https=new HttpsPanel(saved.Https,()=>(int)port.Value);
        void UpdateUrl()
        {
            try { url.Text=https.Value.Url((int)port.Value); }
            catch (InvalidDataException) { url.Text="HTTPS 탭에서 주소와 인증서를 선택하세요."; }
        }
        port.ValueChanged+=(_,_)=>{ https.PortChanged(); UpdateUrl(); };
        UpdateUrl();
        var access=new CloudAccessPanel(saved.Eleven,()=>services.Options);
        var server=Page("서버",-1,web,Row(Hint("포트"),port,url),
            cloudOnly,Hint("기본 수신은 이 PC 전용입니다. 클라우드 전용 모드에서는 engine이 elevenlabs 또는 openai인 요청만 받습니다."),access);
        var stop=ActionButton("재생 중지");
        play.Click+=async (_,_)=>await Preview(null);
        export.Click+=async (_,_)=>{
            using var save=new SaveFileDialog { Filter="WAV 파일 (*.wav)|*.wav",DefaultExt="wav",FileName="DK-TTS.wav" };
            if (save.ShowDialog(this)==DialogResult.OK) await Preview(save.FileName);
        };
        stop.Click+=async (_,_)=>await PlaybackCommand(stop,"play-stop");
        var count=Hint("");
        void CheckSentence()
        {
            string text=sentence.Text.ReplaceLineEndings("\n").Trim();
            string problem=text.Length>100 ? "100자 이내로 줄이세요."
                : !text.Any(char.IsLetterOrDigit) ? "문자나 숫자를 입력하세요."
                : text.Any(c=>char.IsControl(c) && c!='\n') ? "탭 등 제어 문자를 제거하세요." : "";
            play.Enabled=export.Enabled=problem.Length==0;
            count.ForeColor=play.Enabled ? Color.FromArgb(77,96,116) : Color.FromArgb(157,74,15);
            count.Text=$"{text.Length:N0} / 100자  {problem}";
            previewState.Text="";
        }
        sentence.TextChanged+=(_,_)=>CheckSentence();
        CheckSentence();
        void Connect(CloudService service)
        {
            tabs.SelectedTab=connectionPage;
            services.ShowProvider(service);
        }
        var openAi=new OpenAiPanel(saved.OpenAi,saved.Device,saved.Volume,
            ()=>Connect(CloudService.OpenAI),()=>services.Pending(CloudService.OpenAI));
        var openAiTab=Page("OpenAI",0,openAi);
        services.OpenAiSettings+=()=>tabs.SelectedTab=openAiTab;
        var allowed=new HttpVoicePanel(saved,()=>services.Options,()=>openAi.Value);
        Page("호출 음성",0,allowed);
        Page("사용량",0,new UsagePanel(()=>services.Options,()=>openAi.Value,
            ()=>Connect(CloudService.ElevenLabs),()=>tabs.SelectedTab=openAiTab));
        var tlsTab=Page("HTTPS",0,https);
        var localAccess=new LocalAccessPanel(saved);
        var localApi=Page("로컬 API",-1,localAccess);
        var ipPanel=new IpAccessPanel(saved.IpRules,saved.HttpPerMinute);
        var ipPage=Page("IP 관리",0,ipPanel);
        var localPreview=Page("시험 재생",1,Hint(saved.CloudOnly
            ? "로컬 음성 시험입니다. 클라우드 시험은 서비스 연결 또는 OpenAI 탭에서 진행하세요." : hasDraft
            ? "미저장 변경은 반영되지 않습니다. 설정 창에서 먼저 저장하세요."
            : "저장된 설정으로 재생하거나 WAV로 저장합니다."),
            sentence,count,Row(play,stop,export,RewriteDialog.For(sentence)),previewState);
        preview=saved.CloudOnly ? connectionPage : localPreview;

        var cleanup=new CheckBox { Text="캐시와 임시 출력 파일 자동 정리",AutoSize=true,Checked=saved.AutoCleanup };
        NumericUpDown Number(string name,int value,int max) => new() { AccessibleName=name,Width=115,
            Minimum=1,Maximum=max,Value=value,ThousandsSeparator=true };
        var limit=Number("캐시 한도",saved.CacheLimitMiB,1048576);
        var days=Number("캐시 보관 일수",saved.CacheDays,3650);
        var hours=Number("임시 출력 보관 시간",saved.OutputHours,87600);
        void ToggleLimits() => limit.Enabled=days.Enabled=hours.Enabled=cleanup.Checked;
        cleanup.CheckedChanged+=(_,_)=>ToggleLimits();
        ToggleLimits();
        var open=ActionButton("폴더 열기");
        open.Click+=(_,_)=>{
            try
            {
                Directory.CreateDirectory(CachePath);
                using var folder=Process.Start(new ProcessStartInfo(CachePath) { UseShellExecute=true });
            }
            catch (Exception e) { Warn(e.Message); }
        };
        var refreshCache=ActionButton("새로 고침");
        refreshCache.Click+=async (_,_)=>await RefreshCache(refreshCache);
        var empty=ActionButton("관리 캐시 비우기");
        empty.Click+=async (_,_)=>{
            if (MessageBox.Show(this,"이 버전에서 관리하는 전체 문장 캐시를 삭제할까요? 사용 중인 파일과 출력 사본은 유지합니다.",
                Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            empty.Enabled=false;
            try
            {
                string count=await Controller.Run("cache-clear");
                if (IsDisposed) return;
                await RefreshCache(refreshCache);
                if (!IsDisposed) MessageBox.Show(this,$"관리 캐시 {count}개를 삭제했습니다.",Text);
            }
            catch (Exception e) { Warn(e.Message); }
            finally { if (!IsDisposed) empty.Enabled=true; }
        };
        var enabled=new CheckBox { Text="전체 문장 캐시 사용",AutoSize=true,Checked=saved.CacheEnabled };
        var cache=Page("캐시",-1,enabled,cacheState,Row(open,refreshCache,empty),cleanup,
            Row(limit,Hint("MiB까지 캐시 유지")),Row(days,Hint("일 동안 사용하지 않은 캐시 정리")),
            Row(hours,Hint("시간이 지난 임시 출력 정리")),Hint("엔진에서 관리하는 파일만 자동 정리합니다."));

        words.Text=saved.Pronunciations.ReplaceLineEndings();
        var add=ActionButton("항목 추가");
        var change=ActionButton("줄 수정");
        var locate=ActionButton("오류 찾기");
        locate.Name="dictionaryError";
        var import=ActionButton("UTF-8 가져오기");
        import.Click+=(_,_)=>ImportWords();
        var feedback=Hint("");
        feedback.MaximumSize=new Size(450,0);
        var example=new TextBox { Name="dictionaryExample",Dock=DockStyle.Top,AccessibleName="사전 확인 문장",
            PlaceholderText="적용할 문장 입력 (예: DK 안내입니다.)" };
        var applied=new TextBox { Name="dictionaryReading",Dock=DockStyle.Top,AccessibleName="사전 적용 결과",ReadOnly=true,
            Multiline=true,Height=54,ScrollBars=ScrollBars.Vertical,BackColor=Color.WhiteSmoke };
        var dictionary=Page("발음 사전",1,Hint("한 줄에 원문=발음 입력  ·  대소문자 구분  ·  예시 DK=디케이"),
            words,feedback,Row(add,change,locate,import),example,applied);
        void ShowReading()
        {
            string sample=example.Text.Trim();
            applied.ForeColor=Color.FromArgb(25,42,62);
            try
            {
                if (sample.Length==0) { applied.Text="저장 전 사전 적용 결과를 글자로 확인합니다."; return; }
                if (sample.Length>100 || !sample.Any(char.IsLetterOrDigit) || sample.Any(char.IsControl))
                    throw new ArgumentException("문자 또는 숫자를 포함한 1~100자로 입력하세요.");
                var draft=saved with { Pronunciations=words.Text.ReplaceLineEndings("\n") };
                string result=draft.ApplyDictionary(sample);
                applied.Text=(sample==result ? "변경 없음  " : "적용 결과  ")+result;
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException)
            {
                applied.ForeColor=Color.FromArgb(157,74,15);
                applied.Text=e.Message;
            }
        }
        void SelectLine(int index)
        {
            words.Focus();
            int start=words.GetFirstCharIndexFromLine(index);
            if (start<0) return;
            words.Select(start,words.Lines[index].Length);
            words.ScrollToCaret();
        }
        bool CheckWords(bool select)
        {
            string text=words.Text.ReplaceLineEndings("\n");
            int line=0;
            try
            {
                var entries=Preferences.ParseEntries(text,out line);
                feedback.ForeColor=Color.FromArgb(77,96,116);
                feedback.Text=$"{entries.Count:N0}개 항목  ·  {text.Length:N0} / 8,192자";
                return true;
            }
            catch (InvalidDataException e)
            {
                feedback.ForeColor=Color.FromArgb(157,74,15);
                feedback.Text=e.Message;
                if (select)
                {
                    tabs.SelectedTab=dictionary;
                    if (line>0) SelectLine(line-1);
                    else words.Focus();
                }
                return false;
            }
        }
        void UpdateDraft()
        {
            locate.Enabled=!CheckWords(false);
            ShowReading();
        }
        void Edit(bool append)
        {
            int? index=append ? null : words.GetLineFromCharIndex(words.SelectionStart);
            string line=index is int i ? words.Lines.ElementAtOrDefault(i) ?? "" : "";
            if (!append && string.IsNullOrWhiteSpace(line)) { Warn("수정할 줄에 커서를 놓으세요."); return; }
            string? next=EditWord(index,line);
            if (next==null) return;
            words.Text=next.ReplaceLineEndings();
            SelectLine(index ?? words.Lines.Length-1);
        }
        add.Click+=(_,_)=>Edit(true);
        change.Click+=(_,_)=>Edit(false);
        locate.Click+=(_,_)=>CheckWords(true);
        words.TextChanged+=(_,_)=>UpdateDraft();
        example.TextChanged+=(_,_)=>ShowReading();
        UpdateDraft();
        ok.Click+=(_,_)=>{
            foreach (var provider in new[]{CloudService.ElevenLabs,CloudService.OpenAI})
            {
                if (!services.Pending(provider)) continue;
                Connect(provider);
                return;
            }
            if (!CheckWords(true)) return;
            try
            {
                if (access.NewPermissionIssue() is string issue)
                {
                    tabs.SelectedTab=server;
                    Warn(issue);
                    return;
                }
                if (localAccess.NewPermissionIssue() is string localIssue)
                {
                    tabs.SelectedTab=localApi;
                    Warn(localIssue);
                    return;
                }
                if (openAi.NewPermissionIssue() is string aiIssue)
                {
                    tabs.SelectedTab=openAiTab;
                    Warn(aiIssue);
                    return;
                }
                HttpsOptions endpoint;
                try { endpoint=https.Value; }
                catch (InvalidDataException e) { tabs.SelectedTab=tlsTab; Warn(e.Message); return; }
                string rules;
                try { rules=ipPanel.Value; }
                catch (InvalidDataException e) { tabs.SelectedTab=ipPage; Warn(e.Message); return; }
                Result=(localAccess.Apply() with { OpenAi=openAi.Value with { HttpPairs=allowed.OpenAiPairs },Https=endpoint,IpRules=rules,HttpPerMinute=ipPanel.PerMinute,CloudOnly=cloudOnly.Checked,Eleven=access.Apply() with { HttpPairs=allowed.ElevenPairs },RunAtLogin=login.Checked,HttpEnabled=web.Checked,Port=(int)port.Value,
                    CacheEnabled=enabled.Checked,AutoCleanup=cleanup.Checked,CacheLimitMiB=(int)limit.Value,
                    CacheDays=(int)days.Value,OutputHours=(int)hours.Value,
                    Pronunciations=words.Text.ReplaceLineEndings("\n") }).Validate();
                DialogResult=DialogResult.OK;
            }
            catch (Exception e) { tabs.SelectedTab=connectionPage; Warn(e.Message); }
        };

        var refresh=ActionButton("새로 고침");
        var clear=ActionButton("대기열 비우기");
        refresh.Click+=async (_,_)=>await RefreshStatus(refresh);
        clear.Click+=async (_,_)=>{
            await PlaybackCommand(clear,"queue-clear");
            if (!IsDisposed) await RefreshStatus(refresh);
        };
        var saveReport=ActionButton("진단 저장");
        saveReport.Click+=(_,_)=>{
            if (!refresh.Enabled || diagnostic.TextLength==0) return;
            string snapshot=diagnostic.Text;
            using var file=new SaveFileDialog { Filter="텍스트 파일 (*.txt)|*.txt",DefaultExt="txt",
                FileName=$"DK-TTS-{DateTime.Now:yyyyMMdd-HHmmss}.txt" };
            if (file.ShowDialog(this)!=DialogResult.OK) return;
            try { File.WriteAllText(file.FileName,snapshot,new UTF8Encoding(true)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { Warn("진단 파일을 저장하지 못했습니다. 쓰기 가능한 폴더를 선택하세요."); }
        };
        refresh.EnabledChanged+=(_,_)=>saveReport.Enabled=refresh.Enabled;
        var status=Page("진단",0,diagnostic,Row(refresh,saveReport,clear));
        tabs.SelectedIndexChanged+=async (_,_)=>{
            if (tabs.SelectedTab==server) { UpdateUrl(); access.RefreshStatus(); }
            else if (tabs.SelectedTab==localApi) localAccess.RefreshStatus();
            else if (tabs.SelectedTab==cache) await RefreshCache(refreshCache);
            else if (tabs.SelectedTab==status) await RefreshStatus(refresh);
        };
    }

    string? EditWord(int? index,string line)
    {
        using var dialog=new Form { Text=index==null ? "사전 항목 추가" : $"사전 {index+1}번째 줄 수정",
            StartPosition=FormStartPosition.CenterParent,ShowInTaskbar=false,ShowIcon=false,Font=Font,
            AutoScaleDimensions=new SizeF(96,96),AutoScaleMode=AutoScaleMode.Dpi,
            ClientSize=new Size(415,265),Padding=new Padding(12),MinimizeBox=false,MaximizeBox=false };
        string[] pair=line.Split('=',2,StringSplitOptions.TrimEntries);
        var key=new TextBox { AccessibleName="원문",Text=pair[0],Dock=DockStyle.Top,PlaceholderText="예시 DK" };
        var value=new TextBox { AccessibleName="발음",Text=pair.ElementAtOrDefault(1) ?? "",
            Dock=DockStyle.Top,PlaceholderText="예시 디케이" };
        var apply=ActionButton(index==null ? "추가" : "수정");
        var cancel=ActionButton("취소");
        cancel.DialogResult=DialogResult.Cancel;
        var error=Hint("");
        error.MaximumSize=new Size(370,0);
        error.ForeColor=Color.FromArgb(157,74,15);
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,AutoScroll=true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        foreach (var control in new Control[]{Hint("원문"),key,Hint("발음"),value,error,Row(apply,cancel)})
            layout.Controls.Add(control);
        dialog.Controls.Add(layout);
        dialog.AcceptButton=apply;
        dialog.CancelButton=cancel;
        string? next=null;
        apply.Click+=(_,_)=>{
            try
            {
                next=Preferences.EditEntry(words.Text,index,key.Text,value.Text);
                dialog.DialogResult=DialogResult.OK;
            }
            catch (InvalidDataException e) { error.Text=e.Message; }
        };
        return dialog.ShowDialog(this)==DialogResult.OK ? next : null;
    }

    void Warn(string message)
    {
        if (!IsDisposed) MessageBox.Show(this,message,Text,MessageBoxButtons.OK,MessageBoxIcon.Warning);
    }

    internal string ReadWords(string path)
    {
        using var stream=File.OpenRead(path);
        using var reader=new StreamReader(stream,new UTF8Encoding(true,true),false);
        var buffer=new char[16385];
        int read=reader.ReadBlock(buffer,0,buffer.Length);
        string entries=new string(buffer,0,read).ReplaceLineEndings("\n");
        if (entries.Length>8192 || entries.Contains('\0')) throw new InvalidDataException("8,192자 이내의 텍스트 파일을 선택하세요.");
        (Result with { Pronunciations=entries }).Validate();
        return entries;
    }

    void ImportWords()
    {
        using var file=new OpenFileDialog { Filter="텍스트 파일 (*.txt)|*.txt|모든 파일 (*.*)|*.*" };
        if (file.ShowDialog(this)!=DialogResult.OK) return;
        try
        {
            var entries=ReadWords(file.FileName);
            if (words.TextLength!=0 && MessageBox.Show(this,"편집 중인 사전을 파일 내용으로 바꿀까요?",Text,
                MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            words.Text=entries.ReplaceLineEndings();
        }
        catch (DecoderFallbackException) { Warn("UTF-8 인코딩으로 저장한 파일을 선택하세요."); }
        catch (Exception e) { Warn(e.Message); }
    }

    async Task Preview(string? output)
    {
        sentence.ReadOnly=true;
        play.Enabled=export.Enabled=false;
        previewState.Text=output==null ? "재생 준비 중…" : "WAV 저장 중…";
        try
        {
            await Controller.Preview(sentence.Text.ReplaceLineEndings("\n").Trim(),output);
            if (!IsDisposed) previewState.Text=output==null ? "재생 종료" : "WAV를 저장했습니다.";
        }
        catch (Exception e) { if (!IsDisposed) previewState.Text="시험 요청 실패"; Warn(e.Message); }
        finally { if (!IsDisposed) { sentence.ReadOnly=false; play.Enabled=export.Enabled=true; } }
    }

    async Task PlaybackCommand(Button source,string command)
    {
        source.Enabled=false;
        try { await Controller.Run(command); }
        catch (Exception e) { Warn(e.Message); }
        finally { if (!IsDisposed) source.Enabled=true; }
    }

    static string CacheSummary()
    {
        long bytes=0,count=0;
        var directory=new DirectoryInfo(CachePath);
        if (directory.Exists)
            foreach (var file in directory.EnumerateFiles("*.wav"))
            {
                string key=Path.GetFileNameWithoutExtension(file.Name);
                if (key.Length!=64 || !key.All(char.IsAsciiHexDigitUpper) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                try { bytes+=file.Length; count++; }
                catch (FileNotFoundException) { }
            }
        return $"전체 문장 캐시    {count:N0}개    {bytes/1048576d:N2} MiB";
    }

    async Task RefreshCache(Button source)
    {
        if (!source.Enabled) return;
        source.Enabled=false;
        try
        {
            string summary=await Task.Run(CacheSummary);
            if (!IsDisposed) cacheState.Text=summary;
        }
        catch (Exception e) { if (!IsDisposed) cacheState.Text="캐시 정보 조회 실패"; Warn(e.Message); }
        finally { if (!IsDisposed) source.Enabled=true; }
    }

    internal static string[] DiagnosticLines(JsonElement root)
    {
        // Never echo arbitrary strings, error payloads or device names into the report.
        string Field(string key) => root.TryGetProperty(key,out var value) &&
            value.ValueKind==JsonValueKind.Number && value.TryGetDecimal(out var n) ? n.ToString() : "—";
        string? Code(JsonElement item,string key) => item.TryGetProperty(key,out var v) &&
            v.ValueKind==JsonValueKind.String ? v.GetString() : null;
        IEnumerable<string> Recent()
        {
            if (!root.TryGetProperty("ipHistory",out var entries) || entries.ValueKind!=JsonValueKind.Array) yield break;
            foreach (var item in entries.EnumerateArray().Take(8))
                if (item.ValueKind==JsonValueKind.Object && item.TryGetProperty("time",out var t) &&
                    t.ValueKind==JsonValueKind.Number && t.TryGetInt64(out long seconds) && seconds is >=0 and <253402214400 &&
                    item.TryGetProperty("allowed",out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    yield return $"  {DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime:MM-dd HH:mm:ss}  {(a.GetBoolean()?"허용":"차단")}";
        }
        string engine=Code(root,"engine") switch {
            "ppaso"=>"ppaso", "windows"=>"windows", "supertonic"=>"supertonic", _=>"—" };
        if (Code(root,"httpEngine")==Preferences.CloudEngine) engine="클라우드 전용 서버";
        bool mismatch=Code(root,"version")!=ProductBuild.Version || Code(root,"edition")!=Preferences.Edition;
        string worker=Code(root,"lastWorkerFailure") switch {
            "load-timeout"=>"로딩 시간 초과", "load-transport"=>"시작 통신 실패",
            "render-timeout"=>"합성 시간 초과", "render-transport"=>"합성 통신 실패", _=>"—" };
        static bool Flag(JsonElement item,string key) =>
            item.TryGetProperty(key,out var field) && field.ValueKind==JsonValueKind.True;
        string Summary(JsonElement item)
        {
            string when=item.TryGetProperty("at",out var at) && at.ValueKind==JsonValueKind.String &&
                at.TryGetDateTimeOffset(out var date) ? date.ToLocalTime().ToString("MM-dd HH:mm:ss") : "—";
            string provider=Code(item,"provider") switch { "openai"=>"OpenAI · ", "elevenlabs"=>"ElevenLabs · ", _=>"" };
            string stage=Code(item,"kind") switch {
                "engine-start"=>"엔진 시작", "http-start"=>"서버 시작", "http-stop"=>"서버 중지",
                "worker"=>"Ppaso 작업자", "render"=>"합성", "device"=>"장치", "playback"=>"재생",
                "queue"=>"재생 대기열", "busy"=>"서버 혼잡", "cloud-wait"=>"합성 대기 시간 초과",
                "provider-auth"=>"공급자 인증", "provider-network"=>"공급자 통신",
                "provider-timeout"=>"응답 시간 초과", "provider-limit"=>"공급자 한도",
                "provider-realtime"=>"Realtime 연결·응답", "provider-response"=>"공급자 응답",
                "pcm-delivery"=>"PCM 전달", "budget-limit"=>"전송 한도", "budget-record"=>"전송량 기록",
                "ip-settings"=>"설정 읽기", "ip-denied"=>"IP 차단", "http-rate"=>"분당 요청 한도",
                "local-key"=>"로컬 인증", "local-access"=>"로컬 권한", "voice-policy"=>"음성 권한",
                "cloud-only"=>"전용 서버", "model"=>"모델", "cleanup"=>"자동 정리",
                "speed" or "input"=>"입력 검증", "preview"=>"시험 재생", "cloud"=>"클라우드",
                "http"=>"HTTP 요청", _=>"기타" };
            string outcome=Flag(item,"fallback") ? " · 로컬 대체 처리" :
                Flag(item,"partial") ? " · PCM 전송 중단" :
                item.TryGetProperty("httpStatus",out var s) && s.ValueKind==JsonValueKind.Number &&
                s.TryGetInt32(out int code) && code is >=400 and <=599 ? $" · HTTP {code}" : "";
            return $"{when}  {provider}{stage}{outcome}";
        }
        IEnumerable<string> Issues()
        {
            if (!root.TryGetProperty("recentIssues",out var list) || list.ValueKind!=JsonValueKind.Array ||
                list.GetArrayLength()<2) yield break;
            yield return "이전 진단 기록 · 최신순";
            foreach (var item in list.EnumerateArray().Skip(1).Take(7))
                if (item.ValueKind==JsonValueKind.Object) yield return "  "+Summary(item);
        }
        string issue="최근 오류 기록 없음";
        string tip="";
        if (root.TryGetProperty("lastIssue",out var last) && last.ValueKind==JsonValueKind.Object)
        {
            int status=last.TryGetProperty("httpStatus",out var number) && number.ValueKind==JsonValueKind.Number &&
                number.TryGetInt32(out var http) && http is >=400 and <=599 ? http : 0;
            issue="최근 진단  "+Summary(last);
            tip=Code(last,"kind") switch {
                "device" or "playback"=>"출력 장치를 확인하고 새로 고침 후 다시 선택하세요.",
                "queue"=>"재생 대기열이 가득 찼습니다. 재생이 끝나면 다시 요청하세요.",
                "busy"=>"HTTP 요청이 밀려 있습니다. 동시 요청 수를 줄이세요.",
                "local-key"=>"로컬 API 탭에서 전용 키 발급 여부와 호출 앱의 Bearer 키를 확인하세요.",
                "engine-start"=>"선택한 로컬 엔진과 모델 설치 상태를 확인하세요.",
                "http-start"=>"수신 주소, 포트 사용 여부와 HTTPS 인증서 설정을 확인하세요.",
                "http-stop"=>"서버 상태를 다시 조회하고 필요하면 트레이에서 종료 후 다시 여세요.",
                "worker"=>"Ppaso 작업자 응답 실패. 대기 시간이 지난 뒤 다시 요청하세요.",
                "cloud-wait"=>"대기 시간을 초과해 합성을 시작하지 않았습니다. 대기열을 확인하세요.",
                "provider-auth"=>"공급자 API 키와 선택한 모델의 합성 권한을 확인하세요.",
                "provider-limit"=>"공급자 계정 사용량과 요청 제한을 확인하세요.",
                "provider-network" or "provider-timeout"=>"공급자 연결과 사용량을 확인하세요. 전송 후 실패해도 비용이 발생할 수 있습니다.",
                "provider-response"=>"모델·화자와 응답 음성 형식을 확인하세요.",
                "provider-realtime"=>"OpenAI Realtime 연결, 모델 사용 권한과 응답 형식을 확인하세요.",
                "pcm-delivery"=>"클라이언트의 연결과 수신 상태를 확인하세요.",
                "budget-limit"=>"사용량 탭에서 공급자별 하루·월간 전송 한도와 잔여량을 확인하세요.",
                "budget-record"=>"사용량 탭에서 기록 상태와 PC 날짜를 확인하고 설정을 다시 저장하세요.",
                "voice-policy"=>"호출 음성 탭에서 허용된 모델·화자 조합을 확인하세요.",
                "model"=>"모델 설치와 한국어 화자 목록을 확인하세요.",
                "local-access"=>"로컬 API 탭에서 해당 동작의 권한과 로컬 대체 조건을 확인하세요.",
                "http-rate"=>"IP 관리에서 분당 요청 한도를 확인하고 Retry-After 이후에 다시 요청하세요.",
                "ip-denied"=>"IP 관리에서 호출 PC에 적용되는 허용·차단 규칙을 확인하세요.",
                "ip-settings"=>"설정 파일과 API 권한을 확인하고 저장 및 적용을 누르세요.",
                "cloud-only"=>"전용 모드에서는 engine을 elevenlabs 또는 openai로 지정하고 로컬 대체를 끄세요.",
                "preview"=>"시험 재생을 마친 뒤 스피커 재생을 다시 요청하세요.",
                "cloud"=>status switch {
                    400=>"클라우드 속도는 0.70~1.20배, 소수점 둘째 자리까지 지원합니다.",
                    401=>"호출 앱의 DK 접근 키와 Authorization 헤더를 확인하세요.",
                    403=>"서버 또는 OpenAI 탭의 동작별 권한과 서비스 연결을 확인하세요.",
                    429=>"하루·월간 전송 한도와 구독 사용량을 확인하세요.",
                    504=>"클라우드 응답 시간 초과. 사용량 확인 후 다시 시도하세요.",
                    _=>"클라우드 연결과 선택한 모델·화자, DK 접근 키를 확인하세요."
                },
                "speed"=>"Ppaso 속도를 0.80~1.20배로 지정하세요.",
                "cleanup"=>"자동 정리 실패. 저장 폴더 권한과 사용 중인 파일을 확인하세요.",
                "input"=>"입력 길이와 사전 적용 후 발음, 속도를 확인하세요.",
                "render"=>"합성 실패. 엔진과 저장 공간을 확인하세요.",
                _=>status switch {
                    400=>"JSON 형식과 문장 길이(1~100자), 속도를 확인하세요.",
                    403=>"수신 주소, 포트, 요청 출처와 권한을 확인하세요.",
                    404 or 405=>"API 경로와 메서드를 확인하세요. 합성은 POST, 조회는 GET입니다.",
                    408=>"요청이 지연됐습니다. 본문 전송 상태를 확인하세요.",
                    413=>"요청 본문을 8,192바이트 이내로 줄이세요.",
                    415=>"Content-Type을 application/json으로 지정하세요.",
                    _=>"엔진 상태를 확인하고 반복되면 진단을 저장하세요."
                }
            };
            if (Flag(last,"fallback")) tip="로컬 음성으로 대체 처리했습니다. 중복 방송을 피하려면 재생 상태를 먼저 확인하세요.";
            if (Flag(last,"partial")) tip+=" 미완성 PCM은 폐기하고 재요청 전 사용량을 확인하세요.";
        }
        if (root.TryGetProperty("retryAfterMs",out var delay) && delay.ValueKind==JsonValueKind.Number &&
            delay.TryGetInt64(out long ms) && ms>0)
            tip+=$"  Ppaso 작업자 재시도 대기 중입니다. {Math.Ceiling(ms/1000d)}초 후 다시 요청하세요.";
        return [
            $"DK TTS Engine  ·  {Preferences.Edition}  ·  v{ProductBuild.Version}",
            mismatch ? "엔진 판·버전 불일치 또는 미확인. 종료 후 같은 폴더에서 다시 여세요."
                : $"조회  {DateTime.Now:yyyy-MM-dd HH:mm:ss}    엔진 버전 일치",
            issue, tip,
            $"엔진  {engine}    PID  {Field("pid")}    {(root.TryGetProperty("httpSecure",out var secure) && secure.ValueKind==JsonValueKind.True?"HTTPS":"HTTP")} 포트  {Field("httpPort")}",
            $"가동 시간  {Field("uptimeSec")}초    메모리  {Field("memoryMiB")} MiB",
            $"HTTP PCM  완료 {Field("pcmCompleted")}    중단 {Field("pcmInterrupted")}    최근 첫 전송 {Field("pcmFirstMs")} ms",
            $"클라우드 합성 {Field("cloudCalls")} (OpenAI {Field("openAiCalls")})    캐시 {Field("cloudHits")}    병합 {Field("cloudJoined")}    로컬 대체 {Field("cloudFallbacks")}",
            $"로컬 요청  {Field("requests")}    신규 합성  {Field("calls")}    캐시 적중  {Field("hits")}",
            $"합성 실패  {Field("failed")}    평균 처리 시간  {Field("averageMs")} ms",
            $"재생  {Field("played")}    대기  {Field("queued")}    재생 실패  {Field("playFailures")}",
            $"IP 판정  허용 {Field("ipAllowed")}    차단 {Field("ipDenied")}    한도 초과 {Field("httpLimited")}",
            .. Recent(),
            $"HTTP 합성 대기  {Field("httpWaiting")}건    누적 대기  {Field("httpQueueMs")} ms",
            $"자동 정리 오류  {Field("cleanupErrors")}",
            $"작업자 장애  {Field("workerFailures")}    복구  {Field("workerRecoveries")}",
            $"최근 작업자 오류  {worker}    재시도까지  {Field("retryAfterMs")} ms",
            .. Issues()
        ];
    }

    async Task RefreshStatus(Button source)
    {
        if (!source.Enabled) return;
        source.Enabled=false;
        diagnostic.Text="상태 확인 중…";
        try
        {
            string json=await Controller.Run("status",true);
            if (IsDisposed) return;
            if (json=="") { diagnostic.Text="상주 엔진이 꺼져 있습니다. 트레이 메뉴에서 엔진 재시작을 선택하세요."; return; }
            using var document=JsonDocument.Parse(json);
            diagnostic.Lines=DiagnosticLines(document.RootElement);
        }
        catch (Exception) { if (!IsDisposed) diagnostic.Text="상태 조회 실패. 엔진 실행 상태를 확인하세요."; }
        finally { if (!IsDisposed) source.Enabled=true; }
    }
}
