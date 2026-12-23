internal sealed class PresetDialog : Form
{
    internal RewritePreset? Saved { get; private set; }

    internal PresetDialog(RewriteSettings current,RewritePreset selected,bool edit)
    {
        Text=edit ? "프리셋 수정" : "사용자 프리셋 추가";
        Font=new Font("Malgun Gothic",10);
        AutoScaleMode=AutoScaleMode.Dpi;
        StartPosition=FormStartPosition.CenterParent;
        ShowInTaskbar=false;
        ClientSize=new Size(510,405);
        MinimumSize=new Size(465,390);
        Padding=new Padding(15);
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,AutoScroll=true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        Controls.Add(layout);
        void Add(Control control,bool fill=false)
        {
            layout.RowStyles.Add(fill ? new RowStyle(SizeType.Percent,100) : new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(control,0,layout.RowCount++);
        }
        void LabelRow(string text) => Add(new Label { Text=text,AutoSize=true,MaximumSize=new Size(430,0) });
        var name=new TextBox { Dock=DockStyle.Top,AccessibleName="이름",Text=edit ? selected.Name : "" };
        var mode=new ComboBox { Dock=DockStyle.Top,DropDownStyle=ComboBoxStyle.DropDownList,AccessibleName="기본 방식" };
        mode.Items.AddRange(CodexRewrite.Modes);
        mode.SelectedItem=selected.Mode;
        var instruction=new TextBox { Dock=DockStyle.Fill,Multiline=true,ScrollBars=ScrollBars.Vertical,
            AccessibleName="추가 지시문",Text=selected.Instruction.ReplaceLineEndings(),
            PlaceholderText="예) 짧고 정중한 문장으로 작성하고 층수와 구역 코드를 그대로 유지하세요." };
        LabelRow("프리셋 이름 · 최대 32자");
        Add(name);
        LabelRow("기본 방식");
        Add(mode);
        LabelRow("추가 지시문 · 최대 300자");
        Add(instruction,true);
        LabelRow("이름과 지시문은 이 PC에 저장됩니다. 지시문은 가공할 때 원문과 함께 외부로 전송됩니다. 민감한 정보는 입력하지 마세요.");
        var status=new Label { AutoSize=true,ForeColor=Color.FromArgb(157,74,15),MaximumSize=new Size(430,0) };
        Add(status);
        var actions=new FlowLayoutPanel { Dock=DockStyle.Top,AutoSize=true };
        var save=new Button { AutoSize=true,Text="프리셋 저장" };
        var cancel=new Button { AutoSize=true,Text="취소",DialogResult=DialogResult.Cancel };
        actions.Controls.AddRange([save,cancel]);
        Add(actions);
        CancelButton=cancel;
        void Count() => status.Text=$"{CodexRewrite.Normalize(instruction.Text).Length} / 300자";
        instruction.TextChanged+=(_,_)=>Count();
        Count();
        save.Click+=(_,_)=>{
            var preset=new RewritePreset(edit ? selected.Id : Guid.NewGuid().ToString("N"),
                name.Text.Trim(),(string)mode.SelectedItem!,CodexRewrite.Normalize(instruction.Text));
            try { current.Put(preset); }
            catch (InvalidDataException e) { status.Text=e.Message;return; }
            Saved=preset;
            DialogResult=DialogResult.OK;
        };
    }
}
