internal sealed class HttpsPanel : UserControl
{
    sealed record Choice(string Label,string Id,string Address="");
    readonly CheckBox enabled=new() { AutoSize=true,Text="HTTPS로 수신 · 기존 HTTP 서버 대체" };
    readonly ComboBox addresses=Picker("수신 어댑터와 IP 주소"), certificates=Picker("서버 인증서");
    readonly TextBox url=new() { AccessibleName="예상 서버 주소",ReadOnly=true,Dock=DockStyle.Top };
    readonly Label result=Hint("");
    readonly Button reload=new() { AutoSize=true,Text="목록 새로 고침" };
    readonly Button check=new() { AutoSize=true,Text="바인딩 사전 점검" };
    readonly Func<int> port;
    bool loaded,busy;

    static ComboBox Picker(string name) => new() {
        AccessibleName=name,Dock=DockStyle.Top,DropDownStyle=ComboBoxStyle.DropDownList,
        DisplayMember=nameof(Choice.Label),DropDownWidth=620
    };
    static Label Hint(string text) => new() { AutoSize=true,Text=text,UseMnemonic=false,
        MaximumSize=new Size(445,0),ForeColor=Color.FromArgb(77,96,116) };

    internal HttpsOptions Value
    {
        get
        {
            if (!enabled.Checked) return new();
            if (addresses.SelectedItem is not Choice address)
                throw new InvalidDataException("수신할 어댑터와 IP 주소를 선택하세요.");
            if (certificates.SelectedItem is not Choice cert)
                throw new InvalidDataException("컴퓨터 개인 저장소의 서버 인증서를 선택하세요.");
            return new HttpsOptions(address.Id,address.Address,cert.Id).Validate();
        }
    }

    internal HttpsPanel(HttpsOptions initial,Func<int> port)
    {
        this.port=port;
        Dock=DockStyle.Fill;
        Margin=Padding.Empty;
        var row=new FlowLayoutPanel { Dock=DockStyle.Top,AutoSize=true,Margin=Padding.Empty };
        row.Controls.AddRange([reload,check]);
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,AutoScroll=true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        Control[] rows=[
            enabled,Hint("끄면 이 PC의 HTTP 주소만 사용합니다. 포트는 서버 탭에서 변경하세요."),
            Hint("수신 어댑터와 IP 주소"),addresses,Hint("서버 인증서 · 로컬 컴퓨터 → 개인"),certificates,
            Hint("예상 서버 주소"),url,row,result,
            Hint("사설 IP 수신 시 같은 PC도 사설 주소를 사용하세요. IP 허용 규칙과 접근 키가 필요합니다. 서버의 인증서 바인딩과 방화벽은 자동 변경하지 않습니다.")
        ];
        layout.RowCount=rows.Length;
        for (int i=0;i<rows.Length;i++)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(rows[i],0,i);
        }
        Controls.Add(layout);
        enabled.Checked=initial.Enabled;
        // Keep saved choices when the user edits a different tab or hardware is temporarily unavailable.
        if (initial.Enabled)
        {
            addresses.SelectedIndex=addresses.Items.Add(new Choice("저장된 주소 · "+initial.Address,initial.Adapter,initial.Address));
            certificates.SelectedIndex=certificates.Items.Add(new Choice("저장된 인증서 · "+initial.Thumbprint,initial.Thumbprint));
        }
        VisibleChanged+=(_,_)=>{ if (Visible) UpdatePanel(); };
        enabled.CheckedChanged+=(_,_)=>UpdatePanel();
        addresses.SelectedIndexChanged+=(_,_)=>{ if (!busy) UpdatePanel(); };
        certificates.SelectedIndexChanged+=(_,_)=>{ if (!busy) UpdatePanel(); };
        reload.Click+=(_,_)=>_ = Run(true);
        check.Click+=(_,_)=>_ = Run(false);
        UpdatePanel();
    }

    internal void PortChanged() => UpdatePanel();

    void UpdatePanel()
    {
        result.Text="";
        addresses.Enabled=certificates.Enabled=reload.Enabled=enabled.Checked && !busy;
        check.Enabled=reload.Enabled && addresses.SelectedIndex>=0 && certificates.SelectedIndex>=0;
        try { url.Text=enabled.Checked && !check.Enabled ? "" : Value.Url(port()); }
        catch (InvalidDataException e) { url.Text=""; result.Text=e.Message; }
        if (Visible && reload.Enabled && !loaded) _=Run(true);
    }

    static bool Replace(ComboBox box,Choice[] entries)
    {
        var previous=box.SelectedItem as Choice;
        box.Items.Clear();
        box.Items.AddRange(entries);
        if (previous==null) return false;
        int match=Array.FindIndex(entries,x=>x.Id==previous.Id && x.Address==previous.Address);
        box.SelectedIndex=match>=0 ? match : box.Items.Add(previous with { Label="현재 없음 · "+(previous.Address=="" ? previous.Id : previous.Address) });
        return match<0;
    }

    async Task Run(bool refresh)
    {
        if (busy) return;
        loaded=busy=true;
        enabled.Enabled=false;
        UpdatePanel();
        result.Text=refresh ? "주소와 인증서 확인 중…" : "HTTP.sys 바인딩 확인 중…";
        int number=port();
        string message="";
        bool ok=false;
        try
        {
            if (refresh)
            {
                var items=await Task.Run(()=>(
                    Addresses:HttpsOptions.Addresses().Select(x=>new Choice(x.Label,x.Adapter,x.Address)).ToArray(),
                    Certificates:HttpsOptions.Certificates().Select(x=>new Choice(x.Label,x.Thumbprint)).ToArray()));
                if (IsDisposed) return;
                bool missing=Replace(addresses,items.Addresses);
                missing|=Replace(certificates,items.Certificates);
                ok=!missing && items.Addresses.Length>0 && items.Certificates.Length>0;
                message=missing ? "이전 선택 항목을 찾지 못했습니다. 다시 선택하거나 목록을 새로 고치세요."
                    : $"수신 주소 {items.Addresses.Length}개 · 서버 인증서 {items.Certificates.Length}개";
            }
            else
            {
                var options=Value;
                await Task.Run(()=>options.Check(number));
                ok=true;
                message="바인딩 확인 완료 · URL 예약과 실제 접속은 서버 시작 후 확인하세요.";
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        { message=e.Message; }
        catch (Exception) { message="주소와 인증서 저장소, HTTP.sys 바인딩 조회 권한을 확인하세요."; }
        finally
        {
            if (!IsDisposed)
            {
                busy=false;
                enabled.Enabled=true;
                UpdatePanel();
                if (refresh || number==port())
                {
                    result.ForeColor=ok ? Color.FromArgb(0,106,102) : Color.DarkRed;
                    result.Text=message;
                }
            }
        }
    }
}
