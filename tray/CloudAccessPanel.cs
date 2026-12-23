using System.ComponentModel;
using System.Security.Cryptography;

internal abstract class HttpKeyPanel : TableLayoutPanel
{
    readonly CloudService service;
    readonly string label;
    readonly Label status=Hint("");
    readonly Button issue=new() { AutoSize=true,Text="DK 접근 키 발급" };
    readonly Button revoke=new() { AutoSize=true,Text="즉시 폐기",Enabled=false };

    protected static Label Hint(string text) => new() { AutoSize=true,Text=text,UseMnemonic=false,
        MaximumSize=new Size(445,0),ForeColor=Color.FromArgb(77,96,116) };

    protected HttpKeyPanel(CloudService service,string label)
    {
        this.service=service;
        this.label=label;
        issue.Text=label+" 발급";
        AutoSize=true;
        Dock=DockStyle.Top;
        ColumnCount=1;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
    }

    protected void AddKeyControls()
    {
        Controls.Add(Hint("권한은 메인 창의 저장 및 적용 후 반영됩니다. 키 변경은 즉시 적용됩니다."));
        var buttons=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top,Margin=Padding.Empty };
        buttons.Controls.AddRange([issue,revoke]);
        Controls.Add(buttons);
        Controls.Add(status);
        Controls.Add(Hint($"호출 헤더  Authorization: Bearer <{label}>\n공급자 API 키는 호출 앱에 전달하지 마세요."));
        issue.Click+=(_,_)=>ChangeKey(false);
        revoke.Click+=(_,_)=>ChangeKey(true);
    }

    protected abstract string? Missing(bool hasAccessKey);
    protected const string StoreError="Windows 자격 증명 관리자에 접근할 수 없습니다.";

    internal void RefreshStatus()
    {
        try
        {
            bool exists=ServiceKeyStore.Exists(service);
            issue.Text=label+(exists ? " 교체" : " 발급");
            issue.Enabled=true;
            revoke.Enabled=exists;
            status.Text=Missing(exists) ?? label+" 사용 준비 완료";
        }
        catch (Win32Exception)
        {
            issue.Enabled=revoke.Enabled=false;
            status.Text=StoreError;
        }
    }

    void ChangeKey(bool remove)
    {
        try
        {
            bool exists=ServiceKeyStore.Exists(service);
            string action=remove ? "폐기" : exists ? "교체" : "발급";
            string message=$"이 Windows 사용자의 {label}를 즉시 {action}할까요?\n"+
                (exists ? "기존 키는 더 이상 사용할 수 없습니다. " : "")+"설정을 취소해도 되돌릴 수 없습니다.";
            if (MessageBox.Show(this,message,label,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            if (remove) ServiceKeyStore.Delete(service);
            else
            {
                string key=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                ServiceKeyStore.Save(service,key);
                ShowIssuedKey(key);
            }
            RefreshStatus();
        }
        catch (Win32Exception) { status.Text=StoreError; }
    }

    void ShowIssuedKey(string key)
    {
        using var dialog=new Form { Text=$"새 {label}",StartPosition=FormStartPosition.CenterParent,
            Font=Font,ShowInTaskbar=false,MinimizeBox=false,MaximizeBox=false,
            ClientSize=new Size(565,188),Padding=new Padding(16),FormBorderStyle=FormBorderStyle.FixedDialog };
        var field=new TextBox { ReadOnly=true,Text=key,Multiline=true,Height=62,Dock=DockStyle.Top,AccessibleName=$"발급된 {label}" };
        var close=new Button { Text="닫기",Dock=DockStyle.Bottom,Height=34,DialogResult=DialogResult.OK };
        dialog.Controls.Add(field);
        dialog.Controls.Add(new Label { Dock=DockStyle.Top,Height=50,
            Text="이 창에서만 키를 확인할 수 있습니다. 안전하게 보관하세요.\n키를 잃어버리면 새로 교체해야 합니다." });
        dialog.Controls.Add(close);
        dialog.CancelButton=close;
        dialog.Shown+=(_,_)=>field.SelectAll();
        dialog.ShowDialog(this);
        field.Clear();
    }
}

internal sealed class CloudAccessPanel : HttpKeyPanel
{
    readonly CheckBox audio,play,cache,stream;
    readonly ElevenOptions original;
    readonly Func<ElevenOptions> selected;

    internal CloudAccessPanel(ElevenOptions initial,Func<ElevenOptions> selected)
        : base(CloudService.DkHttp,"DK 접근 키")
    {
        original=initial;
        this.selected=selected;
        Controls.Add(new Label { AutoSize=true,Text="ElevenLabs HTTP 권한 · 아래 DK 접근 키는 OpenAI와 공유",ForeColor=Color.FromArgb(0,106,102) });
        Controls.Add(Hint("허용하면 DK 접근 키를 가진 앱이 추가 확인 없이 발음 사전 적용 후의 문장을 ElevenLabs로 보내며 비용이 발생할 수 있습니다."));
        audio=new CheckBox { AutoSize=true,Text="WAV 반환 허용 (audio)",Checked=initial.HttpAudio };
        play=new CheckBox { AutoSize=true,Text="스피커 재생 허용 (play)",Checked=initial.HttpPlay };
        stream=new CheckBox { AutoSize=true,Text="실시간 PCM 전송 허용 (stream)",Checked=initial.HttpStream };
        cache=new CheckBox { AutoSize=true,Text="완성된 문장 음성을 디스크에 저장 (전체 문장 캐시 사용 시)",Checked=initial.HttpCache };
        var permissions=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top,Margin=Padding.Empty };
        permissions.Controls.AddRange([audio,play]);
        Controls.Add(permissions);
        Controls.Add(stream);
        Controls.Add(cache);
        AddKeyControls();
    }

    internal ElevenOptions Apply() => selected() with {
        HttpAudio=audio.Checked,HttpPlay=play.Checked,HttpStream=stream.Checked,HttpCache=cache.Checked
    };

    protected override string? Missing(bool hasAccessKey)
    {
        if (!hasAccessKey) return "먼저 DK 접근 키를 발급하세요.";
        if (!ServiceKeyStore.Exists(CloudService.ElevenLabs)) return "서비스 연결에서 ElevenLabs API 키를 저장하세요.";
        if (!selected().Ready) return "서비스 연결에서 한국어 모델과 화자를 선택하세요.";
        return null;
    }

    internal string? NewPermissionIssue()
    {
        // Missing credentials must never prevent revocation or unrelated changes.
        if ((!audio.Checked || original.HttpAudio) && (!play.Checked || original.HttpPlay) && (!stream.Checked || original.HttpStream)) return null;
        try { return Missing(ServiceKeyStore.Exists(CloudService.DkHttp)); }
        catch (Win32Exception) { return StoreError; }
    }
}

internal sealed class LocalAccessPanel : HttpKeyPanel
{
    readonly ComboBox audio,play;
    readonly CheckBox statusAccess,catalog;
    readonly Preferences saved;
    static readonly string[] Modes=["open","key","deny"];

    internal LocalAccessPanel(Preferences initial) : base(CloudService.DkLocal,"로컬 전용 키")
    {
        saved=initial;
        Controls.Add(Hint("내부망 수신 시 키 없이 허용도 로컬 전용 키가 필요합니다. 클라우드용 DK 접근 키와 별개입니다."));
        ComboBox AddMode(string name,string mode)
        {
            var box=new ComboBox { AccessibleName=name,DropDownStyle=ComboBoxStyle.DropDownList,Width=190 };
            box.Items.AddRange(["키 없이 허용","로컬 전용 키 필요","차단"]);
            box.SelectedIndex=Array.IndexOf(Modes,mode);
            var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top };
            row.Controls.Add(new Label { Text=name,Width=150,AutoSize=false,Height=30,TextAlign=ContentAlignment.MiddleLeft });
            row.Controls.Add(box);
            Controls.Add(row);
            return box;
        }
        audio=AddMode("WAV 반환 (audio)",initial.LocalAudio);
        play=AddMode("스피커 재생 (play)",initial.LocalPlay);
        statusAccess=new CheckBox { AutoSize=true,Text="상태·응답 확인 허용 (로컬 전용 키 필수)",Checked=initial.LocalStatus };
        Controls.Add(statusAccess);
        catalog=new CheckBox { AutoSize=true,Text="엔진·모델·화자 목록 조회 허용 (로컬 전용 키 필수)",Checked=initial.LocalCatalog };
        Controls.Add(catalog);
        Controls.Add(Hint("목록에는 현재 설정된 클라우드 모델과 화자 ID가 포함됩니다."));
        Controls.Add(Hint("클라우드 전용 서버에서도 상태 조회를 설정할 수 있습니다. 로컬 대체는 루프백 일반 서버에서 키 없이 허용된 동작만 가능합니다."));
        AddKeyControls();
    }

    protected override string? Missing(bool hasAccessKey) => hasAccessKey ? null : "로컬 전용 키 미발급";
    internal Preferences Apply() => saved with {
        LocalAudio=Modes[audio.SelectedIndex],LocalPlay=Modes[play.SelectedIndex],LocalStatus=statusAccess.Checked,LocalCatalog=catalog.Checked
    };
    internal string? NewPermissionIssue()
    {
        var next=Apply();
        if ((!next.LocalCatalog || saved.LocalCatalog) && (!next.LocalStatus || saved.LocalStatus) &&
            (next.LocalAudio!="key" || saved.LocalAudio=="key") &&
            (next.LocalPlay!="key" || saved.LocalPlay=="key")) return null;
        try { return ServiceKeyStore.Exists(CloudService.DkLocal) ? null : "먼저 로컬 전용 키를 발급하세요."; }
        catch (Win32Exception) { return StoreError; }
    }
}
