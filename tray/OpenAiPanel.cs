using System.ComponentModel;

internal sealed class OpenAiPanel : UserControl
{
    readonly ElevenOptions original;
    readonly ComboBox model,voice;
    readonly NumericUpDown speed,day,month;
    readonly CheckBox audio,stream,play,cache;
    readonly Label usage=Hint("");

    static Label Hint(string text) => new() { Text=text,AutoSize=true,UseMnemonic=false,
        MaximumSize=new Size(445,0),ForeColor=Color.FromArgb(77,96,116) };

    static FlowLayoutPanel Row(params Control[] items)
    {
        var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top,Margin=Padding.Empty };
        row.Controls.AddRange(items);
        return row;
    }

    static ComboBox Choice(string name,string[] choices,string saved,int width)
    {
        var box=new ComboBox { AccessibleName=name,DropDownStyle=ComboBoxStyle.DropDownList,Width=width };
        box.Items.AddRange(choices);
        // Do not silently replace a previously selected model when the list changes.
        if (saved!="" && !box.Items.Contains(saved)) box.Items.Add(saved);
        box.SelectedItem=saved;
        return box;
    }

    static NumericUpDown Limit(string name,int value) => new() {
        AccessibleName=name,Maximum=100000000,Value=value,ThousandsSeparator=true,Width=115
    };

    internal OpenAiPanel(ElevenOptions saved,string device,int volume,Action connect,Func<bool> pending)
    {
        original=saved;
        Dock=DockStyle.Fill;
        Margin=Padding.Empty;
        model=Choice("OpenAI 모델",OpenAiSpeech.Models,saved.ModelId,260);
        voice=Choice("OpenAI 화자",OpenAiSpeech.Voices,saved.VoiceId,132);
        speed=new NumericUpDown { AccessibleName="OpenAI 속도",Minimum=0.70m,Maximum=1.20m,
            DecimalPlaces=2,Increment=0.01m,Value=saved.Speed,Width=80 };
        day=Limit("OpenAI 하루 전송 한도",saved.DayLimit);
        month=Limit("OpenAI 월간 전송 한도",saved.MonthLimit);
        audio=new CheckBox { AutoSize=true,Text="WAV 반환",Checked=saved.HttpAudio };
        stream=new CheckBox { AutoSize=true,Text="실시간 PCM 전송",Checked=saved.HttpStream };
        play=new CheckBox { AutoSize=true,Text="스피커 재생",Checked=saved.HttpPlay };
        cache=new CheckBox { AutoSize=true,Text="완성된 문장 음성을 디스크에 저장 (전체 문장 캐시 사용 시)",Checked=saved.HttpCache };
        var keys=new Button { Text="OpenAI 키 관리",AutoSize=true };
        keys.Click+=(_,_)=>connect();
        var preview=new Button { Text="시험 합성…",AutoSize=true };
        preview.Click+=(_,_)=>{
            try
            {
                if (pending() || !ServiceKeyStore.Exists(CloudService.OpenAI))
                {
                    connect();
                    return;
                }
                using var dialog=new ElevenPreview(Value,device,volume,true);
                dialog.ShowDialog(this);
                RefreshUsage();
            }
            catch (Win32Exception) { usage.Text="Windows 자격 증명 관리자에 접근할 수 없습니다."; }
        };
        var refresh=new Button { Text="전송량 새로 고침",AutoSize=true };
        refresh.Click+=(_,_)=>RefreshUsage();
        day.ValueChanged+=(_,_)=>RefreshUsage();
        month.ValueChanged+=(_,_)=>RefreshUsage();
        var layout=new TableLayoutPanel { ColumnCount=1,AutoScroll=true,Dock=DockStyle.Fill };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        Control[] rows=[
            Row(keys,Hint("시험 합성에는 OpenAI 키만 필요합니다.")),
            Row(Hint("모델"),model),
            Row(Hint("화자"),voice,Hint("속도 (배)"),speed),
            Row(preview,Hint("문장을 전송하면 비용이 발생할 수 있습니다.")),
            new Label { AutoSize=true,Text="OpenAI HTTP 호출 허용",ForeColor=Color.FromArgb(0,106,102) },
            Hint("HTTP 연동에는 서버 탭의 DK 접근 키도 필요합니다.\n허용한 앱은 추가 확인 없이 유료 요청을 보낼 수 있습니다."),
            Row(audio,stream,play),cache,
            Hint("실시간 모델이 원문을 바꿔 읽을 수 있습니다. 방송 전에 내용을 검토하고 청취자에게 AI 합성 음성임을 알리세요."),
            new Label { AutoSize=true,Text="전송 한도 (글자 수) · 0은 제한 없음",ForeColor=Color.FromArgb(0,106,102) },
            Row(Hint("하루"),day,Hint("월간"),month),
            Row(refresh),usage,
            Hint("이 PC의 전송 시도 글자 수입니다. OpenAI의 실제 청구 금액과 다를 수 있습니다.")
        ];
        layout.RowCount=rows.Length;
        for (int i=0;i<rows.Length;i++)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(rows[i],0,i);
        }
        Controls.Add(layout);
        VisibleChanged+=(_,_)=>{ if (Visible) RefreshUsage(); };
    }

    void RefreshUsage()
    {
        try
        {
            var view=UsageView.Read(Preferences.Root,Value,true,DateOnly.FromDateTime(DateTime.Now));
            usage.Text=view.Summary;
            usage.ForeColor=view.Near ? Color.FromArgb(157,74,15) : ForeColor;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            usage.Text="전송량 기록과 PC 날짜를 확인하세요.";
        }
    }

    internal ElevenOptions Value => original with {
        ModelId=model.SelectedItem as string ?? "",VoiceId=voice.SelectedItem as string ?? "",
        Speed=speed.Value,DayLimit=(int)day.Value,MonthLimit=(int)month.Value,
        HttpAudio=audio.Checked,HttpStream=stream.Checked,HttpPlay=play.Checked,HttpCache=cache.Checked
    };

    internal string? NewPermissionIssue()
    {
        var next=Value;
        if ((!next.HttpAudio || original.HttpAudio) && (!next.HttpStream || original.HttpStream) &&
            (!next.HttpPlay || original.HttpPlay)) return null;
        if (!OpenAiSpeech.Models.Contains(next.ModelId) || !OpenAiSpeech.Voices.Contains(next.VoiceId))
            return "지원되는 OpenAI 모델과 화자를 선택하세요.";
        try
        {
            if (!ServiceKeyStore.Exists(CloudService.OpenAI)) return "서비스 연결에서 OpenAI API 키를 저장하세요.";
            if (!ServiceKeyStore.Exists(CloudService.DkHttp)) return "서버 탭에서 DK 접근 키를 발급하세요.";
        }
        catch (Win32Exception) { return "Windows 자격 증명 관리자에 접근할 수 없습니다."; }
        return null;
    }
}
