using Choice=ServiceProbe.Choice;

internal sealed class ElevenEditor : TableLayoutPanel
{
    readonly ComboBox model=Selector("한국어 모델"),voice=Selector("화자");
    readonly Button preview=new() { Text="시험 합성…",AutoSize=true,Enabled=false };
    ElevenOptions value;
    bool loading,canRequest;
    internal void SetReady(bool ready)
    {
        canRequest=ready;
        RefreshPreview();
    }

    static ComboBox Selector(string label) => new() { AccessibleName=label,Dock=DockStyle.Top,
        DropDownStyle=ComboBoxStyle.DropDownList,DropDownWidth=450,MaxDropDownItems=9 };

    internal ElevenEditor(Preferences initial,Action<ElevenOptions> changed)
    {
        value=initial.Eleven;
        Dock=DockStyle.Top;
        AutoSize=true;
        ColumnCount=2;
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        void Add(string caption,Control control)
        {
            Controls.Add(new Label { Text=caption,AutoSize=true,Margin=new Padding(0,6,8,4) });
            Controls.Add(control);
        }
        Add("한국어 모델",model);
        Add("화자",voice);
        Add("외부 전송",preview);
        void Change(ElevenOptions next)
        {
            if (loading) return;
            value=next;
            changed(value);
            RefreshPreview();
        }
        ClearCatalog();
        model.SelectedIndexChanged+=(_,_)=>Change(value with { ModelId=(model.SelectedItem as Choice)?.Id ?? "" });
        voice.SelectedIndexChanged+=(_,_)=>Change(value with { VoiceId=(voice.SelectedItem as Choice)?.Id ?? "" });
        void Number(string label,decimal current,decimal min,decimal max,Action<decimal> update)
        {
            var field=new NumericUpDown { AccessibleName=label,DecimalPlaces=2,Increment=0.01m,
                Minimum=min,Maximum=max,Value=current,Width=90 };
            field.ValueChanged+=(_,_)=>update(field.Value);
            var row=new FlowLayoutPanel { Dock=DockStyle.Top,AutoSize=true,Margin=Padding.Empty };
            row.Controls.Add(field);
            row.Controls.Add(new Label { AutoSize=true,Text=$"{min:0.00} – {max:0.00}",Margin=new Padding(6,7,0,0) });
            Add(label,row);
        }
        Number("속도",value.Speed,0.7m,1.2m,x=>Change(value with { Speed=x }));
        Number("안정성",value.Stability,0,1,x=>Change(value with { Stability=x }));
        Number("유사도",value.Similarity,0,1,x=>Change(value with { Similarity=x }));
        void Limit(string name,int limit,Action<int> update)
        {
            var number=new NumericUpDown { AccessibleName=name,ThousandsSeparator=true,
                Maximum=100000000,Value=limit,Width=130 };
            number.ValueChanged+=(_,_)=>update((int)number.Value);
            var row=new FlowLayoutPanel { Dock=DockStyle.Top,AutoSize=true,Margin=Padding.Empty };
            row.Controls.Add(number);
            row.Controls.Add(new Label { Text="자  ·  0이면 제한 없음",AutoSize=true,Margin=new Padding(6,7,0,0) });
            Add(name,row);
        }
        Limit("하루 한도",value.DayLimit,x=>Change(value with { DayLimit=x }));
        Limit("월간 한도",value.MonthLimit,x=>Change(value with { MonthLimit=x }));
        preview.Click+=(_,_)=>{
            using var dialog=new ElevenPreview(value,initial.Device,initial.Volume);
            dialog.ShowDialog(this);
        };
        var help=new Label { Text="이 PC의 전송 시도 글자 수를 제한합니다. 한도 상향은 저장 후 적용됩니다.",
            AutoSize=true,ForeColor=Color.FromArgb(77,96,116) };
        Controls.Add(help);
        SetColumnSpan(help,2);
    }

    void RefreshPreview() => preview.Enabled=canRequest && value.Ready;

    internal void ClearCatalog()
    {
        Populate(false,[],false);
        Populate(true,[],false);
    }

    internal void Populate(bool voices,Choice[] choices,bool append)
    {
        var box=voices ? voice : model;
        var id=voices ? value.VoiceId : value.ModelId;
        loading=true;
        box.BeginUpdate();
        try
        {
            var entries=ServiceProbe.Merge(append ? box.Items.Cast<Choice>().ToArray() : [],choices,id);
            box.Items.Clear();
            box.Items.Add(new Choice("",voices ? "화자 선택 안 함" : "모델 선택 안 함"));
            box.Items.AddRange(entries);
            box.SelectedIndex=1+Array.FindIndex(entries,entry=>entry.Id==id);
        }
        finally { box.EndUpdate(); loading=false; }
    }
}

internal sealed class ElevenPreview : Form
{
    CancellationTokenSource? active;
    bool closeWhenStopped;

    internal ElevenPreview(ElevenOptions settings,string device,int volume,bool openAi=false)
    {
        string service=openAi?"OpenAI":"ElevenLabs";
        Text=service+" · 시험 합성";
        Font=new Font("Malgun Gothic",10);
        AutoScaleMode=AutoScaleMode.Dpi;
        StartPosition=FormStartPosition.CenterParent;
        ClientSize=new Size(550,410);
        MinimumSize=new Size(525,420);
        ShowInTaskbar=false;
        Padding=new Padding(16);
        var panel=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,RowCount=7 };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        foreach (int i in Enumerable.Range(0,7))
            panel.RowStyles.Add(i==3 ? new RowStyle(SizeType.Percent,100) : new RowStyle(SizeType.AutoSize));
        Controls.Add(panel);
        var input=new TextBox { AccessibleName="외부 전송 문장",Multiline=true,Dock=DockStyle.Fill,
            ScrollBars=ScrollBars.Vertical,Text="시험 방송입니다. 안내 음성을 확인하고 있습니다." };
        var status=new Label { AutoSize=true,MaximumSize=new Size(475,0),UseMnemonic=false,
            Text=volume==0 ? "음량이 0%입니다. 메인 창에서 음량을 높이면 재생할 수 있습니다."
                : "1~100자 · 발음 사전은 사용하지 않습니다." };
        var usage=new Label { AutoSize=true,MaximumSize=new Size(475,0) };
        var play=new Button { Text="실시간 재생",AutoSize=true };
        var send=new Button { Text="WAV 저장…",AutoSize=true };
        var cancel=new Button { Text="닫기",AutoSize=true };
        var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top };
        row.Controls.AddRange([play,send,RewriteDialog.For(input),cancel]);
        panel.Controls.Add(new Label { Text=$"새 합성은 문장을 {service}에 전송하며 비용이 발생할 수 있습니다.",
            ForeColor=Color.FromArgb(157,74,15),AutoSize=true });
        panel.Controls.Add(new Label { Text=$"모델 {settings.ModelId}  ·  화자 {settings.VoiceId}",
            AutoEllipsis=true,Height=28,Dock=DockStyle.Top,UseMnemonic=false });
        panel.Controls.Add(new Label { Text=$"출력  {WaveDevice.OutputLabel(device,WaveDevice.AllNames())}  ·  음량 {volume}%",
            AutoEllipsis=true,Height=28,Dock=DockStyle.Top,UseMnemonic=false });
        panel.Controls.Add(input);
        panel.Controls.Add(usage);
        panel.Controls.Add(status);
        panel.Controls.Add(row);
        CancelButton=cancel;
        Audio? completed=null;
        UsageView? RefreshUsage()
        {
            try
            {
                var view=UsageView.Read(Preferences.Root,settings,openAi,DateOnly.FromDateTime(DateTime.Now));
                usage.ForeColor=view.Near ? Color.FromArgb(157,74,15) : ForeColor;
                usage.Text=view.Summary;
                return view;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                usage.Text="전송량과 설정 기록을 확인하세요.";
                return null;
            }
        }
        void Idle()
        {
            play.Text=completed==null ? "실시간 재생" : "다시 듣기";
            play.Enabled=volume>0;
            send.Enabled=input.Enabled=cancel.Enabled=true;
            cancel.Text="닫기";
            RefreshUsage();
        }
        Idle();
        input.TextChanged+=(_,_)=>{
            completed=null;
            play.Text="실시간 재생";
            status.Text="문장을 변경했습니다. 새 합성 시 전송 확인이 필요합니다.";
        };
        void Stop()
        {
            cancel.Enabled=false;
            status.Text="재생과 수신을 중단하고 있습니다.";
            active?.Cancel();
        }
        cancel.Click+=(_,_)=>{ if (active==null) Close(); else Stop(); };
        FormClosing+=(_,e)=>{
            if (active==null) return;
            e.Cancel=true;
            closeWhenStopped=true;
            Stop();
        };
        play.Click+=async (_,_)=>await Run(true);
        send.Click+=async (_,_)=>await Run(false);

        async Task Run(bool listen)
        {
            if (active!=null) return;
            string text;
            try { text=new Request(input.Text).Normalize().Text; }
            catch (ArgumentException e) { status.Text=e.Message; return; }
            var prior=completed;
            var budget=prior==null ? RefreshUsage() : null;
            if (prior==null && (budget==null || text.Length>budget.Remaining))
            {
                status.Text=budget?.Forecast(text.Length) ?? "전송 한도를 확인하지 못했습니다. 사용량 탭을 확인하세요.";
                return;
            }
            string? path=null;
            if (!listen)
            {
                using var save=new SaveFileDialog { Filter="WAV 파일 (*.wav)|*.wav",FileName=service+".wav",
                    OverwritePrompt=false,RestoreDirectory=true };
                if (save.ShowDialog(this)!=DialogResult.OK) return;
                if (File.Exists(save.FileName)) { status.Text="기존 파일 보호를 위해 새 파일명을 선택하세요."; return; }
                path=save.FileName;
            }
            if (prior==null && MessageBox.Show(this,
                $"다음 {text.Length}자를 {service}에 한 번 전송하고 {(listen ? "바로 재생" : "WAV로 저장")}할까요?\n"+
                $"{budget!.Forecast(text.Length)} · 중단하거나 저장에 실패해도 과금될 수 있습니다.\n\n{text}",
                Text,MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
            using var stop=new CancellationTokenSource();
            active=stop;
            play.Enabled=send.Enabled=input.Enabled=false;
            cancel.Text="중단";
            status.Text=prior==null ? "음성 수신 준비 중…" : "완성된 음성을 사용합니다.";
            Audio? received=null;
            var watch=System.Diagnostics.Stopwatch.StartNew();
            var progress=new Progress<long>(ms=>{
                if (active==stop && !stop.IsCancellationRequested) status.Text=$"재생 중 · 첫 장치 제출 {ms:N0} ms";
            });
            try
            {
                var audio=await Task.Run(async ()=>{
                    using var reservation=listen ? WaveDevice.Reserve(true) : null;
                    IPcmOutput Open() => WaveDevice.OpenStream(device,volume);
                    if (prior==null && openAi)
                    {
                        var savedKey=ServiceKeyStore.ReadVersioned(CloudService.OpenAI)
                            ?? throw new InvalidOperationException();
                        void Recheck()
                        {
                            if (ServiceKeyStore.ReadVersioned(CloudService.OpenAI)?.Stamp!=savedKey.Stamp)
                                throw new InvalidOperationException();
                        }
                        Task<Audio> Generate(Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask>? push,CancellationToken token) =>
                            OpenAiSpeech.GenerateAsync(savedKey.Key,settings,text,token,Preferences.Root,push,Recheck);
                        return listen ? await PcmPlayback.RunAsync(Open,(push,ct)=>Generate(push,ct),stop.Token,
                            ()=>((IProgress<long>)progress).Report(watch.ElapsedMilliseconds),value=>received=value)
                            : await Generate(null,stop.Token);
                    }
                    if (prior==null)
                        return await ElevenSpeech.PreviewAsync(settings,text,stop.Token,listen ? Open : null,
                            ()=>((IProgress<long>)progress).Report(watch.ElapsedMilliseconds),value=>received=value);
                    if (!listen) return prior;
                    return await PcmPlayback.RunAsync(Open,async (push,ct)=>{
                        await push(prior.Pcm,ct);
                        return prior;
                    },stop.Token);
                },stop.Token);
                completed=audio;
                stop.Token.ThrowIfCancellationRequested();
                if (path!=null) ElevenSpeech.SaveWave(audio,path);
                status.Text=$"{(listen ? "재생" : "저장")} 완료 · {audio.Seconds:0.00}초 · 같은 문장은 재전송 없이 재생·저장합니다.";
            }
            catch (Exception ex)
            {
                completed??=received;
                status.Text=stop.IsCancellationRequested ? "중단했습니다." : ex switch {
                    WaveDevice.BusyException e => e.Message,
                    BudgetException e => e.Message,
                    OperationCanceledException => "응답 시간이 초과되었습니다.",
                    HttpRequestException { StatusCode:System.Net.HttpStatusCode.TooManyRequests } => "요청 또는 사용량 한도를 확인하세요.",
                    HttpRequestException { StatusCode:System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
                        => "API 키와 합성 권한을 확인하세요.",
                    HttpRequestException { StatusCode:System.Net.HttpStatusCode.NotFound } =>
                        openAi ? "OpenAI 모델과 사용 권한을 확인하세요." : "ElevenLabs 모델과 화자를 확인하세요.",
                    HttpRequestException { HttpRequestError:HttpRequestError.NameResolutionError or
                        HttpRequestError.SecureConnectionError or HttpRequestError.ConnectionError } network => ServiceProbe.Describe(network),
                    System.Net.WebSockets.WebSocketException => "OpenAI Realtime 연결과 API 키, 모델 사용 권한을 확인하세요.",
                    InvalidDataException => "PCM 음성 형식 또는 응답 길이를 확인하세요.",
                    _ when path!=null && completed!=null => "저장 실패 · 다른 위치를 선택하세요. 다시 전송하지 않습니다.",
                    IOException when listen => "재생 실패 · 출력 장치와 네트워크를 확인하세요.",
                    _ => "합성 실패 · 연결과 모델, 화자, 세부 설정을 확인하세요."
                };
                if (listen && completed!=null)
                    status.Text=(stop.IsCancellationRequested ? "재생 중단" : "재생 실패 · 출력 장치를 확인하세요.")+
                        " · 이 창에서 같은 문장은 재전송 없이 다시 듣거나 저장할 수 있습니다.";
            }
            finally
            {
                active=null;
                if (closeWhenStopped) Close();
                else Idle();
            }
        }
    }
}
