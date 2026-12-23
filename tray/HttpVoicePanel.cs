internal sealed class HttpVoicePanel : UserControl
{
    readonly List<string> elevenPairs,openAiPairs;
    internal string ElevenPairs => string.Join("\n",elevenPairs);
    internal string OpenAiPairs => string.Join("\n",openAiPairs);

    static Label Hint(string text) => new() { Text=text,AutoSize=true,MaximumSize=new Size(460,0),
        UseMnemonic=false,ForeColor=Color.FromArgb(77,96,116) };

    internal HttpVoicePanel(Preferences saved,Func<ElevenOptions> eleven,Func<ElevenOptions> openAi)
    {
        Dock=DockStyle.Fill;
        Margin=Padding.Empty;
        elevenPairs=saved.Eleven.HttpPairs.Split('\n',StringSplitOptions.RemoveEmptyEntries).ToList();
        openAiPairs=saved.OpenAi.HttpPairs.Split('\n',StringSplitOptions.RemoveEmptyEntries).ToList();
        var provider=new ComboBox { AccessibleName="클라우드 공급자",Width=145,DropDownStyle=ComboBoxStyle.DropDownList };
        provider.Items.AddRange(["ElevenLabs","OpenAI"]);
        provider.SelectedIndex=0;
        var add=new Button { AutoSize=true,Text="현재 조합 추가" };
        var remove=new Button { AutoSize=true,Text="선택 제거",Enabled=false };
        var row=new FlowLayoutPanel { AutoSize=true,Dock=DockStyle.Top,Margin=Padding.Empty };
        row.Controls.AddRange([provider,add,remove]);
        var preview=Hint("");
        var count=Hint("");
        var list=new ListView { AccessibleName="추가 허용 조합",Dock=DockStyle.Fill,View=View.Details,
            FullRowSelect=true,HideSelection=false,MultiSelect=false,HeaderStyle=ColumnHeaderStyle.Nonclickable,
            ShowItemToolTips=true,MinimumSize=new Size(0,105) };
        list.Columns.Add("모델 ID",240);
        list.Columns.Add("화자 ID",210);
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,AutoScroll=true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        Control[] rows=[
            Hint("HTTP 요청에서 사용할 모델과 화자를 서비스 연결 또는 OpenAI 탭에서 선택한 뒤 이곳에서 조합을 추가하세요."),
            row,preview,count,list,
            Hint("기본 조합은 목록에 없어도 사용할 수 있습니다. 추가한 조합은 기본값을 바꾼 뒤에도 유지됩니다."),
            Hint("모델별 비용과 화자 사용 권한을 확인하세요. HTTP 동작 권한은 별도로 설정해야 합니다.")
        ];
        layout.RowCount=rows.Length;
        for (int i=0;i<rows.Length;i++)
        {
            layout.RowStyles.Add(rows[i]==list ? new RowStyle(SizeType.Percent,100) : new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(rows[i],0,i);
        }
        Controls.Add(layout);

        List<string> Pairs() => provider.SelectedIndex==0 ? elevenPairs : openAiPairs;
        ElevenOptions Choice() => provider.SelectedIndex==0 ? eleven() : openAi();
        void Display()
        {
            var pairs=Pairs();
            var current=Choice();
            string tab=provider.SelectedIndex==0 ? "서비스 연결" : "OpenAI";
            preview.Text=current.Ready ? $"현재 모델  {current.ModelId}\n현재 화자  {current.VoiceId}"
                : $"{tab} 탭에서 모델과 화자를 모두 선택하세요.";
            bool exists=pairs.Contains(current.ModelId+":"+current.VoiceId);
            add.Enabled=current.Ready && !exists && pairs.Count<32;
            count.Text=$"추가 허용 목록  {pairs.Count} / 32"+
                (exists ? "  ·  현재 조합 등록됨" : pairs.Count>=32 ? "  ·  기존 조합을 먼저 제거하세요." : "");
            list.BeginUpdate();
            list.Items.Clear();
            foreach (string pair in pairs)
            {
                var item=new ListViewItem(pair.Split(':',2)) { ToolTipText=pair };
                list.Items.Add(item);
            }
            list.EndUpdate();
            remove.Enabled=false;
        }
        VisibleChanged+=(_,_)=>{ if (Visible) Display(); };
        provider.SelectedIndexChanged+=(_,_)=>Display();
        list.SelectedIndexChanged+=(_,_)=>remove.Enabled=list.SelectedIndices.Count==1;
        add.Click+=(_,_)=>{
            var current=Choice();
            var pairs=Pairs();
            string pair=current.ModelId+":"+current.VoiceId;
            if (!current.Ready || pairs.Count>=32 || pairs.Contains(pair)) return;
            pairs.Add(pair);
            Display();
            list.Items[pairs.Count-1].Selected=true;
            list.Items[pairs.Count-1].EnsureVisible();
        };
        remove.Click+=(_,_)=>{
            if (list.SelectedIndices.Count!=1) return;
            Pairs().RemoveAt(list.SelectedIndices[0]);
            Display();
        };
        Display();
    }
}
