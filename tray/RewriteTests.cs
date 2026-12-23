using System.Text.Json;

internal static class RewriteTests
{
    static void Presets()
    {
        static void Check(bool value) { if (!value) throw new Exception("Preset test failed"); }
        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Invalid preset accepted");
        }
        var dir=Directory.CreateTempSubdirectory("문장-");
        string root=dir.FullName,path=Path.Combine(root,"codex-rewrite.json"),file=Path.Combine(root,"codex.exe");
        try
        {
            var first=new RewriteStore(root).Load();
            var stale=new RewriteStore(root).Load();
            Check(first.Value.All.Count()==5 && !File.Exists(path));
            var p=new RewritePreset(Guid.NewGuid().ToString("N"),"점검 안내","안내 방송문 작성","정중하게 \"안내\"하세요.\n층수를 유지하세요.");
            var draft=first.Value.Put(p) with { FilePath=file,Selected=p.Id };
            Check(!File.Exists(path) && !CodexProbe.Valid(file));
            first.Save(draft);
            Reject(()=>stale.Save(stale.Value));
            var second=new RewriteStore(root).Load();
            Check(second.Value.Selected==p.Id && second.Value.Presets.Single()==p && second.Value.FilePath==file);
            var changed=p with { Name="점검 방송" };
            second.Save(second.Value.Put(changed));
            Check(second.Value.Presets.Single()==changed && second.Value.Selected==p.Id);
            Reject(()=>draft.Put(p with { Name="간결하게" }));
            Reject(()=>draft.Put(p with { Id=Guid.NewGuid().ToString("N") }));
            Reject(()=>draft.Put(p with { Instruction=new string('가',301) }));
            Reject(()=>draft.Put(p with { Instruction="개행\u202e문자" }));
            Reject(()=>draft.Put(p with { Mode="알 수 없음" }));
            Reject(()=>(draft with { FilePath="codex.exe" }).Validate());
            Reject(()=>(draft with { FilePath=@"\\server\share\codex.exe" }).Validate());
            var full=draft;
            for (int i=1;i<20;i++)
                full=full.Put(p with { Id=Guid.NewGuid().ToString("N"),Name="안내"+i });
            Reject(()=>full.Put(p with { Id=Guid.NewGuid().ToString("N"),Name="추가" }));
            var prompt=CodexRewrite.BuildPrompt(changed,"원문ABC");
            Check(prompt.Contains("층수를 유지하세요.") && !prompt.Contains(changed.Name) &&
                prompt.Split('\n').Length==2 && !File.ReadAllText(path).Contains("ABC"));
            second.Save(second.Value.Remove(changed));
            Check(new RewriteStore(root).Load().Value.Selected==p.Mode);
            File.WriteAllText(path,"{");
            var bad=new RewriteStore(root).Load();
            Check(bad.Damaged && !bad.Unavailable && bad.Value.Presets.Length==0);
            try { bad.Save(draft);throw new Exception("Damaged file overwritten"); }
            catch (IOException) { }
            bad.Save(RewriteSettings.Empty,true);
            string backup=Directory.GetFiles(root,"codex-rewrite.corrupt-*.json").Single();
            Check(File.ReadAllText(backup)=="{" && !new RewriteStore(root).Load().Damaged);
            File.Delete(backup);
            Console.WriteLine("PASS user presets CRUD, default, path, stale edit, limits, prompt separation, backup and recovery");
        }
        finally { File.Delete(path);dir.Delete(); }
    }

    public static void Run()
    {
        Presets();
        static void Check(bool value) { if (!value) throw new Exception("Codex rewrite test failed"); }
        const string source="B1구역 지하 2층을 점검합니다.";
        const string first="{\"type\":\"turn.started\"}\n";
        const string end="{\"type\":\"turn.completed\"}";
        static string Item(string value,string kind="agent_message") =>
            JsonSerializer.Serialize(new { type="item.completed", item=new {type=kind,text=value} })+"\n";
        static string Answer(string text) => Item(JsonSerializer.Serialize(new {text}));
        string answer=Answer(source);
        Check(CodexRewrite.Parse(first+Item("private","reasoning")+answer+end)==source);
        foreach (string events in new[]{first+end,first+answer,first+answer+answer+end,answer+end,
            first+Item("secret","command_execution")+answer+end,first+Item("not json")+end,
            first+Item("{\"text\":\"a\",\"text\":\"b\"}")+end,first+Item("{\"text\":\"a\",\"another\":1}")+end,
            first+Answer(" ")+end,first+Answer("A\u202eB")+end,first+Answer(new string('한',101))+end,
            first+answer+end+"\n{}",new string('A',131073)})
        {
            try { CodexRewrite.Parse(events); }
            catch (Exception e) when (e is InvalidDataException or JsonException) { continue; }
            throw new Exception("Rejected response accepted");
        }
        foreach (string kind in new[]{"turn.failed","error"})
        {
            try { CodexRewrite.Parse(first+answer+JsonSerializer.Serialize(new {type=kind,message="private"})); }
            catch (IOException e) when (!e.Message.Contains("private")) { continue; }
            throw new Exception("CLI failure accepted");
        }
        Check(CodexRewrite.NeedsCheck("문을 열지 말 것","문을 열 것"));
        Check(CodexRewrite.NeedsCheck("접근하지 말도록 하세요","접근하세요"));
        Check(CodexRewrite.Valid(new string('가',100)));
        Check(!CodexRewrite.Valid(new string('가',1001),1000));
        Check(!CodexRewrite.Valid("가\t나"));
        Check(!CodexRewrite.NeedsCheck(source,"B1구역 지하 2층을 점검하겠습니다."));
        foreach (string change in new[]{"B2구역 지하 2층","B1구역 지상 2층","B1구역 지하 3층","B1구역 지하 2층 출입 금지"})
            Check(CodexRewrite.NeedsCheck(source,change));
        Check(CodexRewrite.NeedsCheck("들어가시면 안됩니다.","들어가시면 됩니다."));
        Check(CodexRewrite.NeedsCheck("Don't enter.","Enter."));
        var info=CodexRewrite.Start("codex.exe","test");
        Check(!info.UseShellExecute && info.RedirectStandardInput && info.RedirectStandardError &&
            info.ArgumentList.Contains("--output-schema") && info.ArgumentList.Last()=="-" && info.ArgumentList.Contains("read-only") &&
            info.ArgumentList.Contains("--ephemeral") && info.ArgumentList.Contains("--ignore-user-config"));
        for (int mode=0;mode<CodexRewrite.Modes.Length;mode++)
        {
            string text=source+"\n\"--example\"";
            string prompt=CodexRewrite.BuildPrompt(RewritePreset.Builtins[mode],text);
            using var doc=JsonDocument.Parse(prompt.Split('\n').Last());
            Check(doc.RootElement.GetProperty("text").GetString()==text);
        }
        Console.WriteLine("PASS Codex presets, stdin, JSONL, incomplete and invalid replies, lengths, codes, floors and negation");
    }
}
