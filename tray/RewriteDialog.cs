internal sealed class RewriteDialog : Form
{
    string accepted="";
    CancellationTokenSource? pending;
    bool closing;

    internal static Button For(TextBox input)
    {
        var button=new Button { Text="문장 가공…",AutoSize=true };
        void Sync() => button.Enabled=input.Enabled && !input.ReadOnly;
        input.EnabledChanged+=(_,_)=>Sync();
        input.ReadOnlyChanged+=(_,_)=>Sync();
        Sync();
        button.Click+=(_,_)=>{
            using var dialog=new RewriteDialog(input.Text);
            if (dialog.ShowDialog(input)==DialogResult.OK) input.Text=dialog.accepted.ReplaceLineEndings();
        };
        return button;
    }

    static Label Hint(string text) => new() { Text=text,AutoSize=true,UseMnemonic=false,MaximumSize=new Size(560,0) };
    static TextBox Editor(string label) => new() { Multiline=true,ScrollBars=ScrollBars.Vertical,
        AccessibleName=label,Dock=DockStyle.Fill,MinimumSize=new Size(0,75),AcceptsReturn=true };
    static FlowLayoutPanel Row(params Control[] controls)
    {
        var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top };
        row.Controls.AddRange(controls);
        return row;
    }

    RewriteDialog(string original)
    {
        Text="Codex CLI · 문장 가공";
        Font=new Font("Malgun Gothic",10);
        AutoScaleMode=AutoScaleMode.Dpi;
        StartPosition=FormStartPosition.CenterParent;
        ShowInTaskbar=false;
        ClientSize=new Size(640,650);
        MinimumSize=new Size(560,585);
        Padding=new Padding(16);
        var page=new TableLayoutPanel { Dock=DockStyle.Fill,AutoScroll=true,ColumnCount=1 };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        Controls.Add(page);
        void Add(Control control,bool fill=false)
        {
            page.RowStyles.Add(fill ? new RowStyle(SizeType.Percent,50) : new RowStyle(SizeType.AutoSize));
            page.Controls.Add(control,0,page.RowCount++);
        }
        var file=new TextBox { ReadOnly=true,AccessibleName="실행할 Codex 경로",Text=CodexRewrite.PathChoice,Dock=DockStyle.Fill };
        var select=new Button { Text="파일 선택",AutoSize=true };
        var mode=new ComboBox { DropDownStyle=ComboBoxStyle.DropDownList,AccessibleName="가공 방식",Width=165 };
        var store=new RewriteStore(Preferences.Root).Load();
        var add=new Button { Text="추가",AutoSize=true };
        var edit=new Button { Text="수정",AutoSize=true };
        var remove=new Button { Text="삭제",AutoSize=true };
        var remember=new Button { Text="경로·기본값 저장",AutoSize=true };
        var description=Hint("");
        RewritePreset Choice() => (RewritePreset?)mode.SelectedItem ?? RewritePreset.Builtins[0];
        void Populate(string id)
        {
            mode.BeginUpdate();
            mode.Items.Clear();
            foreach (var item in store.Value.All)
            {
                int i=mode.Items.Add(item);
                if (item.Id==id) mode.SelectedIndex=i;
            }
            mode.EndUpdate();
        }
        Populate(store.Value.Selected);
        var run=new Button { Text="Codex로 전송",AutoSize=true };
        var stop=new Button { Text="중단",AutoSize=true,Enabled=false };
        var source=Editor("원문");
        source.Text=original;
        var result=Editor("가공 결과");
        var status=Hint("");
        var apply=new Button { Text="시험 문장에 적용",AutoSize=true };
        var cancel=new Button { Text="취소",AutoSize=true,DialogResult=DialogResult.Cancel };
        CancelButton=cancel;
        Add(Hint("공식 Codex CLI 실행 파일 경로를 확인하세요. 원문은 외부로 전송되며 사용량이 차감되거나 비용이 발생할 수 있습니다. 민감한 내용은 입력하지 마세요."));
        Add(file);
        Add(Row(select,remember,run,stop));
        Add(Row(mode,add,edit,remove));
        Add(description);
        var title=Hint("");
        Add(title);
        Add(source,true);
        Add(Hint("가공 결과 · 장소, 숫자, 부정 표현을 확인하고 수정하세요. 적용 후 별도로 합성합니다."));
        Add(result,true);
        Add(status);
        Add(Row(apply,cancel));
        string Input() => CodexRewrite.Normalize(source.Text);
        string Output() => CodexRewrite.Normalize(result.Text);
        bool hasResult=false;
        void UpdateState()
        {
            bool idle=pending==null;
            select.Enabled=mode.Enabled=idle;
            var selected=Choice();
            remember.Enabled=idle && !store.Unavailable;
            remember.Text=store.Damaged ? "설정 복구" : CodexProbe.Valid(file.Text) ? "경로·기본값 저장" : "기본값 저장";
            add.Enabled=idle && !store.Damaged && !store.Unavailable && store.Value.Presets.Length<20;
            edit.Enabled=remove.Enabled=idle && selected.Custom;
            string badge=store.Value.Selected==selected.Id ? "기본값 · " : "";
            description.Text=store.Unavailable ? "설정 파일을 읽을 수 없어 저장을 중지했습니다."
                : store.Damaged ? "설정이 손상됐습니다. 설정 복구를 누르면 원본을 보관하고 초기화합니다."
                : badge+selected.Mode+(selected.Custom ? " · "+selected.Instruction.ReplaceLineEndings(" ") : " · 사용자 프리셋은 최대 20개까지 추가할 수 있습니다.");
            source.ReadOnly=!idle;
            result.ReadOnly=!idle || !hasResult;
            title.Text=$"원문 · {Input().Length} / 1,000자";
            run.Enabled=idle && CodexProbe.Valid(file.Text) && CodexRewrite.Valid(Input(),1000);
            stop.Enabled=!idle;
            apply.Enabled=idle && hasResult && CodexRewrite.Valid(Output());
            status.ForeColor=Color.FromArgb(157,74,15);
            status.Text=!idle ? "가공 중입니다. 최대 90초가 걸립니다."
                : !hasResult ? !CodexProbe.Valid(file.Text) ? "로컬 Codex CLI 실행 파일을 선택하세요."
                    : !run.Enabled ? "원문에 문자나 숫자를 포함해 1~1,000자로 입력하세요. 제어 문자는 제외하세요." : "전송 전입니다."
                : !apply.Enabled ? "결과는 제어 문자 없이 1~100자로 작성하세요."
                : $"{Output().Length} / 100자  "+(CodexRewrite.NeedsCheck(Input(),Output()) ? "숫자·코드 또는 부정 표현이 달라졌습니다." : "내용을 직접 확인하세요.");
        }
        void ResetResult()
        {
            hasResult=false;
            result.Clear();
            UpdateState();
        }
        bool Persist(RewriteSettings next,bool recover=false)
        {
            try { store.Save(next,recover);return true; }
            catch (InvalidDataException e) { status.Text=e.Message; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { status.Text="설정을 저장하지 못했습니다. 폴더 권한과 여유 공간을 확인하세요."; }
            return false;
        }
        void Change(bool editing)
        {
            using var dialog=new PresetDialog(store.Value,Choice(),editing);
            if (dialog.ShowDialog(this)!=DialogResult.OK || dialog.Saved is not {} preset) return;
            if (!Persist(store.Value.Put(preset))) return;
            Populate(preset.Id);
            ResetResult();
            status.Text="프리셋을 저장했습니다. 기본으로 사용하려면 기본값을 저장하세요.";
        }
        add.Click+=(_,_)=>Change(false);
        edit.Click+=(_,_)=>Change(true);
        remove.Click+=(_,_)=>{
            var selected=Choice();
            if (!selected.Custom || MessageBox.Show(this,$"‘{selected.Name}’ 프리셋을 삭제할까요?",
                Text,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            if (!Persist(store.Value.Remove(selected))) return;
            Populate(store.Value.Selected);
            ResetResult();
        };
        remember.Click+=(_,_)=>{
            if (store.Damaged)
            {
                if (MessageBox.Show(this,"손상된 문장 가공 설정을 별도로 보관하고 기본값으로 복구할까요?",
                    Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes ||
                    !Persist(RewriteSettings.Empty,true)) return;
                Populate(store.Value.Selected);
                ResetResult();
                status.Text="문장 가공 설정만 초기화했습니다.";
                return;
            }
            bool valid=CodexProbe.Valid(file.Text);
            if (!Persist(store.Value with { FilePath=valid ? file.Text : store.Value.FilePath,Selected=Choice().Id })) return;
            if (valid) CodexRewrite.PathChoice=file.Text;
            UpdateState();
            status.Text=valid ? "실행 경로와 기본 프리셋을 저장했습니다." : "기본 프리셋만 저장했습니다. 실행하려면 파일을 선택하세요.";
        };
        source.TextChanged+=(_,_)=>ResetResult();
        mode.SelectedIndexChanged+=(_,_)=>ResetResult();
        result.TextChanged+=(_,_)=>UpdateState();
        select.Click+=(_,_)=>{
            using var picker=new OpenFileDialog { Filter=CodexProbe.Filter,RestoreDirectory=true };
            if (picker.ShowDialog(this)!=DialogResult.OK) return;
            file.Text=picker.FileName;
            if (CodexProbe.Valid(file.Text)) CodexRewrite.PathChoice=file.Text;
            ResetResult();
        };
        stop.Click+=(_,_)=>{ if (pending!=null) _=pending.CancelAsync();stop.Enabled=false;status.Text="중단 중…"; };
        FormClosing+=(_,e)=>{
            if (pending==null) return;
            closing=true;
            e.Cancel=true;
            _=pending.CancelAsync();
        };
        run.Click+=async (_,_)=>{
            var preset=Choice();
            string originalText=Input();
            string executable=file.Text;
            string task=preset.Mode+(preset.Custom ? "\n"+preset.Instruction.ReplaceLineEndings(" ") : "");
            if (pending!=null || MessageBox.Show(this,
                $"아래 프로그램을 실행해 원문 {originalText.Length}자와 가공 지시를 전송합니다. 사용량 또는 비용이 발생할 수 있습니다.\n\n{task}\n\n{executable}\n\n계속하시겠습니까?",
                Text,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            using var cancelRun=new CancellationTokenSource();
            pending=cancelRun;
            ResetResult();
            string? message=null;
            try
            {
                var text=await CodexRewrite.Generate(executable,preset,originalText,cancelRun.Token);
                cancelRun.Token.ThrowIfCancellationRequested();
                if (!IsDisposed) { hasResult=true;result.Text=text.ReplaceLineEndings(); }
            }
            catch (OperationCanceledException) { message=cancelRun.IsCancellationRequested ? "중단했습니다. 이미 전송한 내용은 회수할 수 없습니다." : "90초를 초과했습니다."; }
            catch (FileNotFoundException) { message="Codex CLI 파일을 다시 선택하세요."; }
            catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException)
            { message="결과를 적용하지 않았습니다. 100자 이내 단일 문장 응답과 CLI 버전을 확인하세요."; }
            catch (Exception) { message="가공 실패 · 서비스 연결에서 CLI 버전과 로그인 상태를 확인하세요."; }
            finally
            {
                pending=null;
                if (!IsDisposed)
                {
                    UpdateState();
                    if (message!=null) status.Text=message;
                    if (closing) Close();
                }
            }
        };
        apply.Click+=(_,_)=>{
            if (!apply.Enabled) return;
            if (CodexRewrite.NeedsCheck(Input(),Output()) && MessageBox.Show(this,
                "숫자·코드 또는 부정 표현에 차이가 있습니다. 원문과 대조했으며 이 결과를 적용하시겠습니까?",
                Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            accepted=Output();
            DialogResult=DialogResult.OK;
        };
        UpdateState();
    }
}
