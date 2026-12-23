using System.Diagnostics;

internal sealed class ModelsForm : Form
{
    static readonly Color Accent=Color.FromArgb(0,106,102);
    static readonly Color Muted=Color.FromArgb(77,96,116);
    readonly Button check=ActionButton("두 모델 업데이트 확인"), stop=ActionButton("중단"), close=ActionButton("닫기");
    readonly CheckBox consent=new() { AutoSize=true,Text="Supertonic 3의 OpenRAIL-M 사용 및 배포 조건에 동의합니다." };
    readonly Label status=Hint("가져오기에서 이전 DK TTS Engine 폴더를 선택하세요. 원본은 유지됩니다.");
    readonly ProgressBar progress=new() { Dock=DockStyle.Top,Height=10,AccessibleName="모델 작업 진행률" };
    readonly string termsPath=Path.Combine(AppContext.BaseDirectory,"model","OpenRAIL-M.txt");
    readonly Dictionary<string,(Label Details,Button Install,Button Import)> cards=new();
    ModelInfo[] models;
    CancellationTokenSource? operation;
    readonly HashSet<string> online=new();
    bool changed;
    string previousFolder="";

    static Label Hint(string text) => new() { Text=text,AutoSize=true,UseMnemonic=false,
        MaximumSize=new Size(558,0),ForeColor=Muted,Margin=new Padding(4,3,4,4) };
    static Button ActionButton(string text) => new() { Text=text,AutoSize=true,Padding=new Padding(8,3,8,3),
        Cursor=Cursors.Hand,BackColor=Color.White,FlatStyle=FlatStyle.Flat,FlatAppearance={ BorderSize=0 } };
    static FlowLayoutPanel Row(params Control[] controls)
    {
        var panel=new FlowLayoutPanel { Dock=DockStyle.Top,AutoSize=true,Margin=Padding.Empty };
        panel.Controls.AddRange(controls);
        return panel;
    }

    public ModelsForm()
    {
        models=ModelStore.Bundled();
        Text="DK TTS Engine · 모델 관리";
        StartPosition=FormStartPosition.CenterParent;
        ShowInTaskbar=false;
        ShowIcon=false;
        AutoScaleDimensions=new SizeF(96,96);
        AutoScaleMode=AutoScaleMode.Dpi;
        Font=new Font("Malgun Gothic",10);
        ForeColor=Color.FromArgb(25,42,62);
        BackColor=Color.FromArgb(242,246,249);
        ClientSize=new Size(640,602);
        MinimumSize=new Size(460,380);
        Padding=new Padding(14);
        var body=new Panel { Dock=DockStyle.Fill,AutoScroll=true };
        var list=new TableLayoutPanel { Dock=DockStyle.Top,AutoSize=true,ColumnCount=1 };
        list.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        body.Controls.Add(list);
        foreach(var model in models) list.Controls.Add(Card(model.Id));
        var restart=Hint("모델 변경 후 트레이 메뉴에서 DK TTS Engine을 종료하고 다시 실행하세요.");
        restart.ForeColor=ForeColor;
        list.Controls.Add(restart);
        stop.Enabled=false;
        stop.Click+=(_,_)=>CancelOperation();
        close.Click+=(_,_)=>Close();
        check.Click+=async (_,_)=>await Run(null);
        consent.CheckedChanged+=(_,_)=>RefreshCards();
        var footer=new TableLayoutPanel { Dock=DockStyle.Bottom,AutoSize=true,ColumnCount=1 };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        footer.Controls.Add(status);
        footer.Controls.Add(progress);
        var buttons=Row(close,stop,check);
        buttons.FlowDirection=FlowDirection.RightToLeft;
        footer.Controls.Add(buttons);
        Controls.Add(body);
        Controls.Add(footer);
        body.BringToFront();
        CancelButton=close;
        FormClosing+=(_,e)=>{
            if (operation==null || e.CloseReason!=CloseReason.UserClosing) return;
            e.Cancel=true;
            DialogResult=DialogResult.None;
            CancelOperation();
        };
        RefreshCards();
    }

    Control Card(string id)
    {
        bool ppaso=id=="ppaso";
        string name=ppaso ? "Ppaso-TTS" : "Supertonic 3 INT8";
        var title=Hint(name);
        title.ForeColor=ForeColor;
        title.Font=new Font(Font,FontStyle.Bold);
        var details=Hint("");
        details.ForeColor=Accent;
        var install=ActionButton("다운로드");
        install.Name=id+"Install";
        install.BackColor=Accent;
        install.ForeColor=Color.White;
        install.Click+=async (_,_)=>await Run(models.Single(m=>m.Id==id));
        var source=ActionButton("원본 페이지 열기");
        source.AccessibleName=name+" 원본 페이지 열기";
        source.Click+=(_,_)=>{
            var model=models.Single(m=>m.Id==id);
            try
            {
                if (!Uri.TryCreate(model.Source,UriKind.Absolute,out var url) || url.Scheme!=Uri.UriSchemeHttps)
                    throw new InvalidDataException();
                Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute=true });
            }
            catch (Exception) { Note("원본 페이지를 열지 못했습니다. 기본 브라우저 설정을 확인하세요.",true); }
        };
        var import=ActionButton("가져오기");
        import.Name=id+"Import";
        import.AccessibleName=name+" 가져오기";
        import.Click+=async (_,_)=>{
            try
            {
                using var picker=new FolderBrowserDialog {
                    Description="이전 DK TTS Engine 폴더 선택 (downloads가 있는 폴더)",
                    UseDescriptionForTitle=true,ShowNewFolderButton=false,SelectedPath=previousFolder
                };
                if (picker.ShowDialog(this)!=DialogResult.OK) return;
                previousFolder=picker.SelectedPath;
                await Run(models.Single(m=>m.Id==id),previousFolder);
            }
            catch (Exception) { Note("이전 설치 폴더를 확인하세요.",true); }
        };
        var actions=Row(install,import,source);
        var card=new TableLayoutPanel { Dock=DockStyle.Top,AutoSize=true,ColumnCount=1,BackColor=Color.White,
            Padding=new Padding(10),Margin=new Padding(0,0,0,10) };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        card.Controls.Add(title);
        card.Controls.Add(details);
        if (ppaso)
        {
            card.Controls.Add(Hint("가져오기 시에도 Python과 wheel 약 24.3 MB를 공급처에서 받습니다.\nMicrosoft VC v14 x64 14.40.33810 이상이 필요합니다."));
            card.Controls.Add(Hint("응급 상황에서는 사람이 검토하고 단독 경보 수단으로 사용하지 마세요."));
        }
        else
        {
            card.Controls.Add(Hint("허용된 용도로만 사용하고 청취자에게 기계가 생성한 음성임을 명시하세요.\n재배포 시 라이선스와 고지를 전달하고 사용 제한을 계약에 반영해야 합니다."));
            if (!File.Exists(termsPath))
                card.Controls.Add(Hint("model/OpenRAIL-M.txt 파일을 복원한 후 모델 관리를 다시 여세요."));
            card.Controls.Add(consent);
            consent.Enabled=File.Exists(termsPath);
            var terms=ActionButton("OpenRAIL-M 전문 보기");
            terms.Click+=(_,_)=>ShowTerms();
            actions.Controls.Add(terms);
        }
        card.Controls.Add(actions);
        cards.Add(id,(details,install,import));
        return card;
    }

    void ShowTerms()
    {
        try
        {
            var license=File.ReadAllText(termsPath);
            using var dialog=new Form { Text="Supertonic 3 · OpenRAIL-M",ShowIcon=false,ShowInTaskbar=false,
                StartPosition=FormStartPosition.CenterParent,Size=Size,Font=Font };
            var text=new TextBox { Dock=DockStyle.Fill,ReadOnly=true,Multiline=true,ScrollBars=ScrollBars.Vertical,
                Text=license.ReplaceLineEndings(),BackColor=Color.White,AccessibleName="OpenRAIL-M 원문" };
            text.Select(0,0);
            var done=ActionButton("닫기");
            done.DialogResult=DialogResult.Cancel;
            done.Dock=DockStyle.Bottom;
            dialog.CancelButton=done;
            dialog.Controls.Add(text);
            dialog.Controls.Add(done);
            dialog.ShowDialog(this);
        }
        catch (Exception) { Note("OpenRAIL-M 원문을 열지 못했습니다. 설치 폴더의 model 파일을 확인하세요.",true); }
    }

    void RefreshCards()
    {
        foreach (var model in models)
        {
            var (details,button,import)=cards[model.Id];
            string? installed=ModelStore.Installed(model.Id);
            bool same=installed==model.Revision;
            bool checkedOnline=online.Contains(model.Id);
            bool needCheck=installed!=null && !same && !checkedOnline;
            string current=installed==null ? "미설치" : installed[..Math.Min(8,installed.Length)];
            string date=DateTimeOffset.FromUnixTimeSeconds(model.Version).ToString("yyyy-MM-dd");
            string available=needCheck ? "업데이트 확인 필요" :
                $"{(checkedOnline ? "호환판" : "기본판")} {date}  ·  {model.Revision[..8]}";
            details.Text=$"현재 {current}    |    {available}    |    모델 {model.Bytes/1e6:N1} MB";
            button.Text=ModelStore.CanResume(model) ? "이어받기" : installed==null ? "다운로드" : same ? "재설치" : "업데이트";
            button.AccessibleName=(model.Id=="ppaso" ? "Ppaso " : "Supertonic ")+button.Text;
            import.Enabled=button.Enabled=operation==null && !needCheck && (model.Id=="ppaso" || consent.Checked);
        }
    }

    void Note(string message,bool error=false)
    {
        status.ForeColor=error ? Color.FromArgb(157,74,15) : Muted;
        status.Text=message+(changed ? "  ·  프로그램 재시작 필요" : "");
    }

    void CancelOperation()
    {
        if (operation==null) return;
        stop.Enabled=false;
        Note("작업 중단을 요청했습니다. 정리가 끝날 때까지 기다려 주세요.");
        operation.Cancel();
    }

    async Task Run(ModelInfo? model,string? previous=null)
    {
        if (operation!=null || (model?.Id=="supertonic" && !consent.Checked)) return;
        using var pending=new CancellationTokenSource();
        operation=pending;
        check.Enabled=consent.Enabled=close.Enabled=false;
        stop.Enabled=true;
        foreach (var card in cards.Values) card.Install.Enabled=card.Import.Enabled=false;
        progress.Style=ProgressBarStyle.Marquee;
        try
        {
            if (model==null)
            {
                Note("두 모델의 호환 업데이트를 확인하고 있습니다…");
                var latest=ModelStore.Bundled();
                var errors=new List<string>();
                var results=new HashSet<string>();
                for (int i=0;i<latest.Length;i++)
                {
                    string id=latest[i].Id;
                    try { latest[i]=await ModelStore.CheckAsync(latest[i],pending.Token); results.Add(id); }
                    catch (Exception e) when (!pending.IsCancellationRequested)
                    {
                        errors.Add(id+" · "+(e is InvalidDataException ? e.Message : "서버 또는 버전 정보 확인 실패"));
                    }
                }
                pending.Token.ThrowIfCancellationRequested();
                if (IsDisposed) return;
                models=latest;
                online.Clear();
                online.UnionWith(results);
                consent.Checked=false;
                int count=models.Count(m=>online.Contains(m.Id) && ModelStore.Installed(m.Id) is string rev && rev!=m.Revision);
                if (errors.Count!=0) Note(string.Join(" / ",errors),true);
                else Note(count==0 ? "설치된 모델에 새 호환 버전이 없습니다." : $"업데이트 가능한 모델이 {count}개 있습니다.");
                return;
            }
            Note(previous==null ? "다운로드를 준비하고 있습니다…" : "이전 모델 파일을 확인하고 있습니다…");
            var report=new Progress<(long Done,long Total)>(value=>{
                if (IsDisposed || operation!=pending || pending.IsCancellationRequested || value.Total<=0) return;
                int percent=(int)Math.Clamp(100d*value.Done/value.Total,0,100);
                progress.Style=ProgressBarStyle.Continuous;
                progress.Value=percent;
                Note($"{value.Done/1e6:N1} / {value.Total/1e6:N1} MB  ·  {percent}%"+
                    (value.Done>=value.Total ? "  ·  파일 확인 중…" : ""));
            });
            var state=new Progress<string>(message=>{
                if (!IsDisposed && operation==pending && !pending.IsCancellationRequested) Note(message);
            });
            await ModelStore.InstallAsync(model,report,state,pending.Token,previous);
            if (IsDisposed) return;
            changed=true;
            Note(previous==null ? "모델 설치가 완료됐습니다." : "기존 모델을 가져왔습니다.");
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested)
        {
            if (!IsDisposed) Note(model!=null && ModelStore.CanResume(model)
                ? previous==null ? "작업을 중단했습니다. 이어받기로 계속할 수 있습니다."
                    : "작업을 중단했습니다. 가져오기를 다시 선택하면 받은 파일을 재사용합니다."
                : "작업을 중단했습니다.");
        }
        catch (Exception ex)
        {
            if (!IsDisposed) Note(ex is HttpRequestException or OperationCanceledException
                ? "서버에 연결하지 못했습니다. 네트워크를 확인하고 다시 시도하세요."
                : "작업 실패  ·  "+ex.Message,true);
        }
        finally
        {
            operation=null;
            if (!IsDisposed)
            {
                progress.Style=ProgressBarStyle.Continuous;
                progress.Value=0;
                check.Enabled=close.Enabled=true;
                consent.Enabled=File.Exists(termsPath);
                stop.Enabled=false;
                RefreshCards();
            }
        }
    }
}
