using System.Text;

internal sealed class IpAccessPanel : UserControl
{
    IpPolicy policy;
    readonly NumericUpDown rate=new() { AccessibleName="서버 전체 분당 요청 한도",Maximum=6000,Width=85 };
    internal int PerMinute => (int)rate.Value;
    readonly ListView list=new() { Dock=DockStyle.Fill,View=View.Details,FullRowSelect=true,
        MultiSelect=false,HideSelection=false,HeaderStyle=ColumnHeaderStyle.Nonclickable,
        AccessibleName="IP 접근 규칙",MinimumSize=new Size(0,105),ShowItemToolTips=true };
    readonly TextBox sample=new() { Width=245,AccessibleName="시험할 단일 IP",PlaceholderText="시험할 단일 IP 주소" };
    readonly Label warnings=Hint(""), result=Hint("");
    readonly Button change=ActionButton("수정"), remove=ActionButton("삭제");
    int Selected => list.SelectedIndices.Count==1 ? list.SelectedIndices[0] : -1;
    internal string Value => IpPolicy.Format(policy.Rules);

    static Button ActionButton(string text) => new() { Text=text,AutoSize=true };
    static Label Hint(string text) => new() { Text=text,AutoSize=true,MaximumSize=new Size(445,0),
        UseMnemonic=false,ForeColor=Color.FromArgb(77,96,116) };
    static FlowLayoutPanel Row(params Control[] controls)
    {
        var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top,Margin=Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }

    internal IpAccessPanel(string saved,int perMinute)
    {
        policy=IpPolicy.Parse(saved);
        rate.Value=perMinute;
        Dock=DockStyle.Fill;
        Margin=Padding.Empty;
        var add=ActionButton("추가");
        var import=ActionButton("가져오기");
        var export=ActionButton("내보내기");
        var test=ActionButton("정책 시험");
        list.Columns.Add("번호",48);
        list.Columns.Add("동작",60);
        list.Columns.Add("활성",55);
        list.Columns.Add("IP 주소 / 범위",210);
        list.Columns.Add("설명",125);
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,AutoScroll=true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        Control[] rows=[
            Hint("기본 수신은 이 PC 전용입니다. 내부망은 HTTPS 탭에서 수신 주소도 설정하세요."),
            Hint("차단 우선 · 미등록 외부 IP 차단 · 전체 차단 시 이 PC도 차단됩니다."),
            Row(Hint("서버 전체 분당 요청 한도"),rate,Hint("0은 제한 없음 · 최대 6000")),
            Row(add,change,remove,import,export),list,warnings,Row(sample,test),result
        ];
        layout.RowCount=rows.Length;
        for (int i=0;i<rows.Length;i++)
        {
            layout.RowStyles.Add(rows[i]==list ? new RowStyle(SizeType.Percent,100) : new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(rows[i],0,i);
        }
        Controls.Add(layout);
        list.SelectedIndexChanged+=(_,_)=>change.Enabled=remove.Enabled=Selected>=0;
        list.ItemActivate+=(_,_)=>EditRule(Selected);
        add.Click+=(_,_)=>EditRule(-1);
        change.Click+=(_,_)=>EditRule(Selected);
        remove.Click+=(_,_)=>{
            int index=Selected;
            if (index<0 || !Confirm($"‘{policy.Rules[index].Address}’ 규칙을 삭제할까요?")) return;
            var rules=policy.Rules.ToList();
            rules.RemoveAt(index);
            Display(IpPolicy.Parse(IpPolicy.Format(rules)));
        };
        import.Click+=(_,_)=>Transfer(true);
        export.Click+=(_,_)=>Transfer(false);
        sample.TextChanged+=(_,_)=>result.Text="";
        test.Click+=(_,_)=>{
            try { result.Text="정책 판정 · "+policy.Evaluate(sample.Text.Trim()); }
            catch (InvalidDataException e) { result.Text=e.Message; }
        };
        sample.KeyDown+=(_,e)=>{
            if (e.KeyCode==Keys.Enter) { e.SuppressKeyPress=true; test.PerformClick(); }
        };
        Display(policy);
    }

    bool Confirm(string text) => MessageBox.Show(this,text,"IP 관리",MessageBoxButtons.YesNo,
        MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes;

    void Display(IpPolicy next,int selected=-1)
    {
        policy=next;
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var rule in next.Rules)
        {
            var item=new ListViewItem((list.Items.Count+1).ToString());
            item.SubItems.Add(rule.Allow ? "허용" : "차단");
            item.SubItems.Add(rule.Enabled ? "예" : "아니요");
            item.SubItems.Add(rule.Address);
            item.SubItems.Add(rule.Description);
            item.ToolTipText=rule.Address+"  "+rule.Description;
            if (!rule.Enabled) item.ForeColor=SystemColors.GrayText;
            list.Items.Add(item);
        }
        list.EndUpdate();
        if (selected>=0)
        {
            list.Items[selected].Selected=true;
            list.Items[selected].EnsureVisible();
        }
        change.Enabled=remove.Enabled=Selected>=0;
        warnings.Text=$"{next.Rules.Count} / 256건  "+next.Warnings;
        warnings.ForeColor=next.Warnings.Length==0 ? Color.FromArgb(77,96,116) : Color.DarkRed;
        result.Text="파일 형식 · 탭으로 구분한 allow/deny, on/off, 주소, 설명(선택)";
    }

    void EditRule(int index)
    {
        var current=index<0 ? new IpRule(false,true,"","") : policy.Rules[index];
        using var dialog=new Form { Text=index<0 ? "IP 규칙 추가" : "IP 규칙 수정",Font=Font,
            AutoScaleMode=AutoScaleMode.Dpi,AutoScaleDimensions=new SizeF(96,96),
            StartPosition=FormStartPosition.CenterParent,ShowInTaskbar=false,FormBorderStyle=FormBorderStyle.FixedDialog,
            MaximizeBox=false,MinimizeBox=false,AutoSize=true,AutoSizeMode=AutoSizeMode.GrowAndShrink,Padding=new Padding(12) };
        var action=new ComboBox { AccessibleName="동작",DropDownStyle=ComboBoxStyle.DropDownList };
        action.Items.AddRange(["차단","허용"]);
        action.SelectedIndex=current.Allow ? 1 : 0;
        var enabled=new CheckBox { Text="활성",Checked=current.Enabled,AutoSize=true };
        var address=new TextBox { Text=current.Address,AccessibleName="IP 주소 또는 범위",Width=410 };
        var note=new TextBox { Text=current.Description,AccessibleName="설명",Width=410 };
        var ok=ActionButton("확인");
        var cancel=ActionButton("취소");
        cancel.DialogResult=DialogResult.Cancel;
        dialog.AcceptButton=ok;
        dialog.CancelButton=cancel;
        var body=new TableLayoutPanel { ColumnCount=1,AutoSize=true,Dock=DockStyle.Top };
        body.Controls.AddRange([Row(action,enabled),Hint("IPv4 / IPv6 단일 주소, CIDR 또는 시작-끝 범위"),address,
            Hint("예시  192.168.1.0/24  ·  192.168.1.5-192.168.1.9"),Hint("설명 (선택, 최대 120자)"),note,Row(ok,cancel)]);
        dialog.Controls.Add(body);
        dialog.Shown+=(_,_)=>address.Focus();
        ok.Click+=(_,_)=>{
            var rules=policy.Rules.ToList();
            var edited=new IpRule(action.SelectedIndex==1,enabled.Checked,address.Text.Trim(),note.Text.Trim());
            if (index<0) rules.Add(edited); else rules[index]=edited;
            try
            {
                Display(IpPolicy.Parse(IpPolicy.Format(rules)),index<0 ? rules.Count-1 : index);
                dialog.DialogResult=DialogResult.OK;
            }
            catch (InvalidDataException e)
            {
                MessageBox.Show(dialog,e.Message,"규칙 확인",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            }
        };
        dialog.ShowDialog(this);
    }

    void Transfer(bool import)
    {
        using FileDialog file=import ? new OpenFileDialog() :
            new SaveFileDialog { FileName="DK-IP.txt",DefaultExt="txt",OverwritePrompt=false,Title="IP 규칙 내보내기 · 새 파일로 저장" };
        file.Filter="IP 규칙 (UTF-8) (*.txt)|*.txt|모든 파일 (*.*)|*.*";
        if (file.ShowDialog(this)!=DialogResult.OK) return;
        try
        {
            var utf8=new UTF8Encoding(false,true);
            if (import)
            {
                using var stream=File.OpenRead(file.FileName);
                using var reader=new StreamReader(stream,utf8,false);
                var buffer=new char[32770];
                int n=reader.ReadBlock(buffer,0,buffer.Length);
                string input=new string(buffer,0,n).TrimStart('\uFEFF');
                if (n==buffer.Length || input.Length>32768) throw new InvalidDataException("최대 32,768자까지 가져올 수 있습니다.");
                var next=IpPolicy.Parse(input);
                if (Confirm($"현재 목록을 파일의 {next.Rules.Count}개 규칙으로 교체할까요?\n{next.Warnings}")) Display(next);
            }
            else
            {
                byte[] bytes=utf8.GetBytes(Value);
                using var stream=new FileStream(file.FileName,FileMode.CreateNew,FileAccess.Write);
                stream.Write(bytes);
                result.Text="규칙 파일을 저장했습니다.";
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            result.Text=e is InvalidDataException ? e.Message : import ? "파일의 읽기 권한과 UTF-8 형식을 확인하세요."
                : "저장할 수 없습니다. 쓰기 가능한 폴더에서 새 파일 이름을 지정하세요.";
        }
    }
}
