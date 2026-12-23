using System.ComponentModel;
using System.Net.Http.Headers;
using System.Text.Json;

internal static class ServiceProbe
{
    internal static string Describe(Exception ex) => ex switch {
        Win32Exception or InvalidDataException => "저장된 키를 확인하세요.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized } => "키가 거부되었습니다.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden } => "목록 조회 권한을 확인하세요.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => "요청 한도를 확인하세요.",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } => "HTTP 404 · 공급자 API 주소와 서비스 상태를 확인하세요.",
        HttpRequestException { StatusCode: { } code } when (int)code>=500 => $"HTTP {(int)code} · 공급자 서비스 상태를 확인하세요.",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "DNS 조회 실패 · 인터넷 연결과 DNS 설정을 확인하세요.",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "TLS 연결 실패 · PC 시간과 인증서 상태를 확인하세요.",
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError } => "네트워크 연결 실패 · 인터넷 연결 상태를 확인하세요.",
        OperationCanceledException => "응답 시간이 초과되었습니다.",
        _ => "모델 목록을 가져오지 못했습니다. 연결 상태를 확인하세요."
    };

    internal sealed record Choice(string Id,string? Name=null)
    {
        public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Id : Id.Length==0 ? Name : $"{Name}  ({Id})";
    }
    internal sealed record Catalog(int Total,Choice[] Items,string? Next=null);

    internal static Choice[] Merge(Choice[] previous,Choice[] incoming,string selected)
    {
        var entries=new Dictionary<string,Choice>(StringComparer.Ordinal);
        foreach (var choice in previous.Concat(incoming))
            if (choice.Id!="") entries[choice.Id]=choice;
        if (selected!="") entries.TryAdd(selected,new Choice(selected,"현재 선택 · 목록 미확인"));
        return entries.Values.ToArray();
    }

    static bool KoreanTts(JsonElement model) =>
        model.TryGetProperty("can_do_text_to_speech",out var tts) && tts.ValueKind==JsonValueKind.True &&
        model.TryGetProperty("languages",out var languages) && languages.ValueKind==JsonValueKind.Array &&
        languages.EnumerateArray().Any(lang=>lang.TryGetProperty("language_id",out var id) &&
            id.GetString()?.Split('-')[0].Equals("ko",StringComparison.OrdinalIgnoreCase)==true);

    static Choice Label(JsonElement entry,string field)
    {
        string id=entry.GetProperty(field).GetString() ?? throw new JsonException();
        string? name=entry.TryGetProperty("name",out var title) ? title.GetString() : null;
        if (!ElevenOptions.ValidId(id)) throw new JsonException();
        return new(id,name);
    }

    internal static async Task<Catalog> CheckAsync(HttpClient client,CloudService service,string key,
        CancellationToken token,bool voices=false,string? next=null)
    {
        if (!ServiceKeyStore.IsValid(key)) throw new InvalidDataException();
        if (service is not (CloudService.ElevenLabs or CloudService.OpenAI))
            throw new ArgumentException("외부 서비스 연결 대상이 아닙니다.");
        bool eleven=service==CloudService.ElevenLabs;
        if (voices && !eleven) throw new ArgumentException("지원하지 않는 서비스입니다.");
        string url=eleven ? "https://api.elevenlabs.io/v1/models" : "https://api.openai.com/v1/models";
        if (voices)
        {
            url="https://api.elevenlabs.io/v2/voices?page_size=10";
            if (next!=null) url+="&next_page_token="+Uri.EscapeDataString(next);
        }
        using var request=new HttpRequestMessage(HttpMethod.Get,url);
        if (eleven) request.Headers.Add("xi-api-key",key);
        else request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        using var response=await client.SendAsync(request,token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var root=doc.RootElement;
        if (!eleven) return new(root.GetProperty("data").GetArrayLength(),[]);
        if (voices)
        {
            var items=root.GetProperty("voices").EnumerateArray().Select(v=>Label(v,"voice_id")).ToArray();
            if (!root.GetProperty("has_more").GetBoolean()) return new(items.Length,items);
            string? cursor=root.GetProperty("next_page_token").GetString();
            if (cursor==null || cursor.Length is 0 or > 2048 || cursor==next) throw new JsonException();
            return new(items.Length,items,cursor);
        }
        return new(root.GetArrayLength(),root.EnumerateArray().Where(KoreanTts).Select(m=>Label(m,"model_id")).ToArray());
    }
}

internal sealed class ServiceConnections : UserControl
{
    static readonly Color Accent=Color.FromArgb(0,106,102), Error=Color.FromArgb(157,74,15);
    static readonly HttpClient Client=new(new HttpClientHandler {
        AllowAutoRedirect=false,UseCookies=false
    }) { Timeout=TimeSpan.FromSeconds(15),MaxResponseContentBufferSize=2*1024*1024 };
    readonly CancellationTokenSource lifetime=new();
    bool initialized;
    readonly TabControl providers=new() { Dock=DockStyle.Fill,AccessibleName="연결 서비스" };
    readonly Dictionary<CloudService,(TabPage Page,TextBox Field)> inputs=new();
    internal event Action? OpenAiSettings;
    internal bool Pending(CloudService service) => inputs.TryGetValue(service,out var input) && input.Field.TextLength>0;

    internal void ShowProvider(CloudService service)
    {
        InitializeVisiblePage();
        if (!inputs.TryGetValue(service,out var input)) return;
        providers.SelectedTab=input.Page;
        input.Field.Focus();
    }

    internal ElevenOptions Options { get; private set; }

    readonly Preferences initial;
    public ServiceConnections(Preferences initial)
    {
        this.initial=initial;
        Options=initial.Eleven;
        Dock=DockStyle.Fill;
        AutoScroll=true;
        BackColor=Color.White;
        Padding=new Padding(2);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        InitializeVisiblePage();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        InitializeVisiblePage();
    }

    void InitializeVisiblePage()
    {
        if (!Visible || initialized || Disposing || IsDisposed) return;
        initialized=true;
        TableLayoutPanel Page(string name)
        {
            var page=new TabPage(name) { BackColor=Color.White,AutoScroll=true,Padding=new Padding(8) };
            var list=new TableLayoutPanel { Dock=DockStyle.Top,AutoSize=true,ColumnCount=1,Margin=Padding.Empty };
            list.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            page.Controls.Add(list);
            providers.TabPages.Add(page);
            return list;
        }
        AddService(Page("ElevenLabs"),CloudService.ElevenLabs);
        AddService(Page("OpenAI 키"),CloudService.OpenAI);
        Page("Codex CLI").Controls.Add(new CodexPanel());
        Controls.Add(providers);
    }

    static Label Hint(string text) => new() { Text=text,AutoSize=true,UseMnemonic=false,
        MaximumSize=new Size(460,0),ForeColor=Color.FromArgb(77,96,116),Margin=new Padding(3,4,3,7) };

    void AddService(TableLayoutPanel list,CloudService service)
    {
        string name=service.ToString();
        var title=Hint(name+" API 키  ·  현재 Windows 계정에 저장");
        title.ForeColor=Accent;
        var input=new TextBox { UseSystemPasswordChar=true,AccessibleName=name+" API 키",
            PlaceholderText="새 API 키 입력",Dock=DockStyle.Top };
        inputs.Add(service,((TabPage)list.Parent!,input));
        var state=Hint("");
        state.AccessibleName=name+" 연결 상태";
        Button Action(string label) => new() { Text=label,AccessibleName=name+" "+label,
            AutoSize=true,Padding=new Padding(6,2,6,2),Cursor=Cursors.Hand };
        var save=Action("키 저장");
        var clear=Action("입력 취소");
        var test=Action("연결 확인");
        var remove=Action("키 삭제");
        var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top,Margin=Padding.Empty };
        var voices=Action("화자 조회");
        var more=Action("다음");
        more.Visible=false;
        var eleven=service==CloudService.ElevenLabs;
        var editor=eleven ? new ElevenEditor(initial,value=>Options=value) : null;
        var usage=Action("사용량");
        usage.Visible=eleven;
        string? next=null;
        void ResetList()
        {
            more.Visible=false;
            next=null;
        }
        row.Controls.AddRange([save,test,remove]);
        voices.Visible=service==CloudService.ElevenLabs;
        row.Controls.AddRange([voices,more,usage]);
        list.Controls.Add(title);
        var entry=new TableLayoutPanel { ColumnCount=2,Dock=DockStyle.Top,AutoSize=true,Margin=Padding.Empty };
        entry.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        entry.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        entry.Controls.Add(input);
        entry.Controls.Add(clear);
        list.Controls.Add(entry);
        list.Controls.Add(row);
        list.Controls.Add(state);
        list.Controls.Add(Hint(eleven
            ? "연결 확인으로 한국어 모델을 불러온 뒤 화자 조회를 누르세요."
            : "연결 확인은 모델 목록을 조회합니다. 합성 권한은 별도로 확인하세요."));
        if (editor!=null) list.Controls.Add(editor);
        else
        {
            var settings=Action("모델·화자 설정");
            settings.Click+=(_,_)=>OpenAiSettings?.Invoke();
            list.Controls.Add(settings);
        }
        list.Controls.Add(Hint("키 변경은 즉시 적용됩니다. 시험 합성 시 비용이 발생할 수 있습니다."));

        bool stored=false,unavailable=false;
        void Note(string message,bool error=false)
        {
            state.ForeColor=error ? Error : Accent;
            state.Text=message;
        }
        void UpdateButtons()
        {
            save.Text=stored ? "키 교체" : "키 저장";
            save.AccessibleName=name+" "+save.Text;
            clear.Enabled=save.Enabled=input.TextLength>0;
            usage.Enabled=voices.Enabled=more.Enabled=test.Enabled=remove.Enabled=stored && input.TextLength==0;
            editor?.SetReady(test.Enabled);
        }
        void RefreshState()
        {
            ResetList();
            editor?.ClearCatalog();
            try
            {
                stored=ServiceKeyStore.Exists(service);
                input.PlaceholderText=stored ? "••••••••   교체하려면 새 키 입력" : "새 API 키 입력";
                Note(stored ? "저장됨 · 연결 확인 전" : "등록된 키 없음");
            }
            catch (Win32Exception)
            {
                stored=false;
                unavailable=true;
                input.Enabled=row.Enabled=false;
                Note("Windows 자격 증명 관리자에 접근할 수 없습니다.",true);
            }
            UpdateButtons();
        }
        RefreshState();
        input.TextChanged+=(_,_)=>{
            UpdateButtons();
            if (input.TextLength>0) Note("입력 중 · 키 저장 또는 입력 취소를 선택하세요.",true);
            else Note(stored ? "기존 키 유지 · 연결 확인 전" : "등록된 키 없음");
        };
        clear.Click+=(_,_)=>{
            input.Clear();
            input.ClearUndo();
            input.Focus();
        };
        save.Click+=(_,_)=>{
            string key=input.Text.Trim();
            if (!ServiceKeyStore.IsValid(key)) { Note("API 키의 길이와 공백을 확인하세요.",true); return; }
            if (stored && !Confirm("교체")) return;
            try
            {
                ServiceKeyStore.Save(service,key);
                input.Clear();
                input.ClearUndo();
                RefreshState();
            }
            catch (Win32Exception) { Note("키를 저장하지 못했습니다.",true); }
        };
        bool Confirm(string action) => MessageBox.Show(this,$"{name} API 키를 즉시 {action}할까요?",
            "서비스 연결",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)==DialogResult.Yes;
        remove.Click+=(_,_)=>{
            if (!Confirm("삭제")) return;
            try { ServiceKeyStore.Delete(service); RefreshState(); }
            catch (Win32Exception) { Note("키를 삭제하지 못했습니다.",true); }
        };
        test.Click+=async (_,_)=>await Query(false);
        voices.Click+=async (_,_)=>await Query(true);
        more.Click+=async (_,_)=>await Query(true,next);
        usage.Click+=async (_,_)=>await Query(false,subscription:true);
        async Task Query(bool voiceList,string? cursor=null,bool subscription=false)
        {
            row.Enabled=input.Enabled=false;
            editor?.SetReady(false);
            if (voiceList && cursor==null) ResetList();
            Note(subscription ? "구독 사용량 조회 중…" : voiceList ? "화자 목록 조회 중…" : "모델 목록 조회 중…");
            var token=lifetime.Token;
            try
            {
                string? key=ServiceKeyStore.Read(service);
                if (key==null) { RefreshState(); return; }
                if (subscription)
                {
                    string summary=await ElevenUsage.QueryAsync(Client,key,token);
                    if (!token.IsCancellationRequested) Note(summary);
                    return;
                }
                var result=await ServiceProbe.CheckAsync(Client,service,key,token,voiceList,cursor);
                if (token.IsCancellationRequested) return;
                if (voiceList)
                {
                    next=result.Next;
                    more.Visible=next!=null;
                }
                editor?.Populate(voiceList,result.Items,append:cursor!=null);
                Note(voiceList ? $"현재 페이지 화자 {result.Total}명" :
                    $"모델 목록 조회 성공 · {result.Total}개" + (service==CloudService.ElevenLabs ?
                    $" 중 한국어 합성 지원 표시 {result.Items.Length}개" : ""));
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Note(subscription ? ex switch {
                    HttpRequestException { StatusCode:System.Net.HttpStatusCode.Forbidden } => "구독 사용량 조회 권한을 확인하세요.",
                    HttpRequestException { StatusCode:System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.TooManyRequests }
                        or OperationCanceledException => ServiceProbe.Describe(ex),
                    _ => "구독 사용량을 확인할 수 없습니다."
                } : ServiceProbe.Describe(ex),true);
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    row.Enabled=input.Enabled=!unavailable;
                    UpdateButtons();
                }
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !lifetime.IsCancellationRequested)
        {
            lifetime.Cancel();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
