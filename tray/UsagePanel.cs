using System.Text.Json;

internal sealed record UsageView(long Day,long Month,int DayLimit,int MonthLimit)
{
    internal static UsageView Read(string root,ElevenOptions draft,bool ai,DateOnly today)
    {
        string folder=ai ? OpenAiSpeech.BudgetRoot(root) : root;
        var counts=ElevenBudget.Read(folder,today);
        var limits=ElevenBudget.Limits(folder,draft,ai?root:null);
        return new(counts.Day,counts.Month,limits.Day,limits.Month);
    }

    static long Left(long count,int limit) => limit==0 ? long.MaxValue : Math.Max(0,limit-count);
    internal long Remaining => Math.Min(Left(Day,DayLimit),Left(Month,MonthLimit));
    internal bool Near => DayLimit>0 && Day>=DayLimit*0.8m || MonthLimit>0 && Month>=MonthLimit*0.8m;
    internal string Summary => $"오늘 {Day:N0}자 · 이번 달 {Month:N0}자 · "+
        (Remaining==long.MaxValue ? "한도 없음" : $"남은 한도 {Remaining:N0}자")+
        (Remaining==0 ? " · 소진" : Near ? " · 80% 이상" : "");
    static string Period(long count,int limit) => limit==0 ? $"{count:N0}자 사용 · 한도 없음"
        : $"{count:N0} / {limit:N0}자 · 잔여 {Left(count,limit):N0}자"+
          (count>=limit ? " · 소진" : count>=limit*0.8m ? " · 80% 이상" : "");
    internal string Detail => $"오늘      {Period(Day,DayLimit)}\n이번 달   {Period(Month,MonthLimit)}";
    internal string Forecast(int length) => Remaining==long.MaxValue ? "글자 수 한도 없음"
        : length>Remaining ? $"전송 한도 부족 · 남은 한도 {Remaining:N0}자"
        : $"이번 요청 후 예상 잔여 {Remaining-length:N0}자";

    public static void Tests()
    {
        var x=new UsageView(79,490,100,500);
        if (!x.Near || x.Remaining!=10 || !x.Forecast(11).Contains("부족") || !x.Forecast(10).Contains("잔여 0자"))
            throw new Exception("Month binding");
        var y=x with { MonthLimit=0 };
        if (y.Near || y.Remaining!=21 || !(y with { Day=80 }).Near ||
            (y with { DayLimit=0 }).Remaining!=long.MaxValue || (y with { DayLimit=50 }).Remaining!=0)
            throw new Exception("Daily threshold");
        Console.WriteLine("PASS remaining, forecast, warning, no limit and lowered limits");
    }
}

internal sealed class UsagePanel : TableLayoutPanel
{
    internal UsagePanel(Func<ElevenOptions> eleven,Func<ElevenOptions> openAi,Action editEleven,Action editAi)
    {
        Dock=DockStyle.Fill;
        AutoScroll=true;
        ColumnCount=1;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        var accent=Color.FromArgb(0,106,102);
        var alert=Color.FromArgb(157,74,15);
        Label Line(string text)
        {
            var label=new Label { AutoSize=true,MaximumSize=new Size(470,0),Text=text,
                Margin=new Padding(3,4,3,5),UseMnemonic=false };
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(label,0,RowCount++);
            return label;
        }
        void ButtonRow(string title,Action click)
        {
            var button=new Button { Text=title,AutoSize=true,Padding=new Padding(6,2,6,2) };
            button.Click+=(_,_)=>click();
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(button,0,RowCount++);
        }
        var stamp=Line("");
        Line("이 PC에서 합성을 시도한 글자 수입니다. 실패·중단도 포함될 수 있습니다. 시험 합성은 저장값과 편집값 중 더 낮은 유효 한도를 사용합니다. 서버에는 저장 후 반영됩니다.");
        Line("ElevenLabs").ForeColor=accent;
        var el=Line("");
        ButtonRow("서비스 연결 · 한도 설정 및 구독 조회",editEleven);
        Line("OpenAI Realtime").ForeColor=accent;
        var ai=Line("");
        var tokens=Line("");
        ButtonRow("OpenAI · 한도 설정",editAi);
        Line("토큰은 이번 달 이 PC에서 완료 응답으로 확인한 합계입니다. 누락될 수 있으며 청구 금액과 다릅니다. Codex CLI 사용량은 포함하지 않습니다.");
        ButtonRow("전송량 새로 고침",Reload);
        VisibleChanged+=(_,_)=>{ if (Visible) Reload(); };

        void Reload()
        {
            var now=DateTime.Now;
            var today=DateOnly.FromDateTime(now);
            stamp.Text=$"공급자별 전송 한도   ·   {now:yyyy-MM-dd HH:mm:ss} 기준";
            void Display(Label label,ElevenOptions options,bool isAi)
            {
                try
                {
                    var view=UsageView.Read(Preferences.Root,options,isAi,today);
                    label.Text=view.Detail;
                    label.ForeColor=view.Near ? alert : ForeColor;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    label.Text="한도 확인 실패 · PC 날짜와 설정 및 전송량 기록을 확인하세요.";
                    label.ForeColor=alert;
                }
            }
            Display(el,eleven(),false);
            Display(ai,openAi(),true);
            try
            {
                var t=OpenAiTotals.Read(OpenAiSpeech.BudgetRoot(Preferences.Root),today);
                tokens.Text=$"토큰 보고 {t.Reported:N0}건 · 미보고 {t.Missing:N0}건\n입력 {t.Input:N0} · 출력 {t.Output:N0} 토큰";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            { tokens.Text="토큰 집계를 읽을 수 없습니다. 글자 수 한도는 별도로 적용됩니다."; }
        }
    }
}
