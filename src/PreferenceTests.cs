static class PreferenceTests
{
    static void MissingCurrent()
    {
        var temp=Directory.CreateTempSubdirectory("dk-missing-");
        try
        {
            string root=temp.FullName;
            var options=new Preferences { LocalPlay="deny", Eleven=new() { DayLimit=5 } };
            options.Save(root);
            string path=Path.Combine(root,Preferences.SettingsFile);
            File.Move(path,path+".offline");
            foreach (bool rollback in new[]{false,true})
            {
                if (rollback) File.WriteAllText(Path.Combine(root,"settings.json"),"{\"Volume\":17}");
                try { Preferences.HttpSettings(root); throw new Exception("missing settings allowed HTTP"); }
                catch (Preferences.HttpSettingsException) { }
                try { Preferences.SavedLimits(root); throw new Exception("missing settings allowed billing"); }
                catch (IOException) { }
                if (Preferences.Load(root).Volume==17) throw new Exception("legacy settings unexpectedly reimported");
            }
            options.Save(root);
            if (Preferences.HttpSettings(root)!=options) throw new Exception("settings not restored");
        }
        finally { temp.Delete(true); }
    }

    static void CheckBudget()
    {
        var folder=Directory.CreateTempSubdirectory("dk-limit-");
        try
        {
            string root=folder.FullName;
            var first=new DateOnly(2026,12,30);
            var options=new ElevenOptions { DayLimit=10,MonthLimit=15 };
            var settings=new Preferences { Eleven=options };
            settings.Save(root);
            if (Preferences.Load(root)!=settings) throw new Exception("Budget save");
            void Reject(Action send)
            {
                try { send(); }
                catch (BudgetException) { return; }
                throw new Exception("Budget not enforced");
            }
            int successful=0;
            Parallel.For(0,12,_=>{
                try
                {
                    ElevenBudget.Reserve(root,new(),2,default,first);
                    Interlocked.Increment(ref successful);
                }
                catch (BudgetException) { }
            });
            if (successful!=5 || ElevenBudget.Read(root,first)!=new ElevenBudget(first,10,10))
                throw new Exception("Concurrent limit");
            Reject(()=>ElevenBudget.Reserve(root,new(),1,default,first));
            var tomorrow=first.AddDays(1);
            Reject(()=>ElevenBudget.Reserve(root,options with { DayLimit=2 },3,default,tomorrow));
            ElevenBudget.Reserve(root,options,5,default,tomorrow);
            Reject(()=>ElevenBudget.Reserve(root,new(),1,default,tomorrow));
            Reject(()=>ElevenBudget.Reserve(root,options,1,default,first));
            var jan=tomorrow.AddDays(1);
            ElevenBudget.Reserve(root,options,1,default,jan);
            if (ElevenBudget.Read(root,jan)!=new ElevenBudget(jan,1,1)) throw new Exception("Month reset");
            string ledger=Path.Combine(root,"eleven-attempts.json");
            File.WriteAllText(ledger,"{}");
            Reject(()=>ElevenBudget.Reserve(root,options,1,default,jan));
            if (File.ReadAllText(ledger)!="{}") throw new Exception("Corrupt ledger overwritten");
            Console.WriteLine("PASS budget save, concurrent attempts, stricter draft, day/year rollover, clock rollback and corrupt ledger");
        }
        finally { folder.Delete(true); }
    }

    public static void Run()
    {
        static void Check(bool condition)
        {
            if (!condition) throw new Exception("설정 복구 회귀 검사 실패");
        }

        Check(EngineSpec.Find("unknown")==null);
        foreach (string name in new[]{"windows","supertonic","ppaso"})
        {
            var spec=EngineSpec.For(name);
            float min=name=="ppaso" ? 0.8f : 0.5f, max=name=="ppaso" ? 1.2f : 2f;
            Check(spec.AcceptsSpeed(min) && spec.AcceptsSpeed(max) && !spec.AcceptsSpeed(float.NaN));
            Check(!spec.AcceptsSpeed(MathF.BitDecrement(min)) && !spec.AcceptsSpeed(MathF.BitIncrement(max)));
            Check(!spec.AcceptsSpeaker(-1) && spec.AcceptsSpeaker(0) && spec.AcceptsSpeaker(1)==(name!="ppaso"));
            Check(spec.RequiresModel==(name!="windows") && spec.UsesThreads==(name!="windows"));
        }
        var root = Directory.CreateTempSubdirectory("dk-settings-").FullName;
        string path = Path.Combine(root,Preferences.SettingsFile);
        try
        {
            Check(Preferences.ParseEntries(" DK = 디케이\r\n\n dk=소문자",out int line).Count==2 && line==0);
            foreach (var (bad,reason) in new[] {
                ("DK=다시","중복"),("누락","형식"),("A==가","형식"),("A=","형식"),
                ("A="+new string('가',101),"100자"),("A=가\t나","제어"),("A=!!","숫자") })
            {
                try { Preferences.ParseEntries("DK=디케이\r\n \r\n"+bad,out line); Check(false); }
                catch (InvalidDataException e)
                {
                    Check(line==3 && e.Message.StartsWith("3번째 줄") && e.Message.Contains(reason)
                        && !e.Message.Contains(bad));
                }
            }
            try { Preferences.ParseEntries(new string('가',8193),out line); Check(false); }
            catch (InvalidDataException) { Check(line==0); }
            string draft=Preferences.EditEntry(" DK = 디케이\r\n\r\n",null," B1 "," 비일 ");
            Check(draft==" DK = 디케이\n\nB1=비일");
            string revised=Preferences.EditEntry(draft,2,"B2","비이");
            Check(revised==" DK = 디케이\n\nB2=비이");
            Check(Preferences.EditEntry("",null,"A","가")=="A=가");
            Check(Preferences.EditEntry("A=가",null,"a","나")=="A=가\na=나");
            foreach (var (index,key,value) in new (int?,string,string)[] {
                (2,"DK","하나"),(null,"B1","둘"),(1,"A","가"),(-1,"A","가"),(3,"A","가"),
                (null,"A=","가"),(null," ","나"),(null,"A","가\nX=나"),(null,"A","가\u2028X"),
                (null,"A","가\t"),(null,"A",new string('나',101)) })
            {
                try { Preferences.EditEntry(draft,index,key,value); Check(false); }
                catch (InvalidDataException e)
                {
                    if (key=="DK") Check(e.Message.Contains("3번째 줄") && e.Message.Contains("1번째 줄"));
                }
            }
            Check(Preferences.EditEntry(new string(' ',8188),null,"A","가").Length==8192);
            try { Preferences.EditEntry(new string(' ',8189),null,"A","가"); Check(false); }
            catch (InvalidDataException) { }
            var original=new Preferences { Pronunciations=draft,Volume=37 };
            original.Save(root);
            var edited=original with { Pronunciations=revised };
            Check(Preferences.Load(root)==original && edited.ApplyDictionary("B2구역 DK")=="비이구역 디케이");
            edited.Save(root,original);
            try { original.Save(root,original); Check(false); }
            catch (IOException) { }
            Check(Preferences.Load(root)==edited);
            Console.WriteLine("PASS dictionary add edit duplicate lines limits draft preview save reload stale edit");
            var defaults = new Preferences();
            if (Preferences.Edition=="Download")
            {
                foreach (var engine in new[]{"ppaso","supertonic"})
                {
                    var external=defaults with { Engine=engine, Speaker=engine=="ppaso"?0:3,
                        Speed=1.15f, HttpEnabled=true, Port=18888 };
                    external.Save(root);
                    Check(Preferences.Load(root)==external);
                    var changed=external with { HttpEnabled=false };
                    changed.Save(root,external);
                    Check(Preferences.Load(root)==changed);
                }
                Console.WriteLine("PASS Download preserves external voice, speed and HTTP settings across saves");
            }
            var dict=defaults with { Pronunciations="DK=디케이\nDK TTS=엔진\n엔진=기계" };
            Check(dict.Validate().ApplyDictionary("DK TTS와 DK, SDK DK2 dk")=="엔진와 디케이, SDK DK2 dk");
            try { (dict with { Pronunciations="DK=가\nDK=나" }).Validate(); Check(false); }
            catch (InvalidDataException) { }
            try { (dict with { Pronunciations="가=가가" }).ApplyDictionary(new string('가',51)); Check(false); }
            catch (ArgumentException) { }
            File.WriteAllText(path,"{\"Volume\":33}");
            Check(Preferences.Load(root)==(defaults with { Volume=33 }));
            string[] broken = ["{", "null", "{\"AutoCleanup\":true,\"CacheDays\":0}",
                "{\"Port\":0}", "{\"Volume\":101}", "{\"Volume\":30,\"Volume\":40}"];
            foreach (var data in broken)
            {
                File.WriteAllText(path,data);
                Parallel.For(0,8,_ => Check(Preferences.Load(root)==defaults));
                Check(!File.Exists(path));
            }
            var backups = Directory.GetFiles(root,"settings.corrupt-*.json");
            Check(backups.Length==broken.Length && backups.Select(File.ReadAllText).Order().SequenceEqual(broken.Order()));

            foreach (bool ai in new[]{false,true})
            {
                try
                {
                    ElevenBudget.Reserve(ai ? OpenAiSpeech.BudgetRoot(root) : root,new(),1,default,openAiRoot:ai?root:null);
                    throw new Exception("Quarantine bypass "+(ai?"OpenAI":"ElevenLabs"));
                }
                catch (BudgetException) { }
            }
            MissingCurrent();
            CheckBudget();
            var options=new ElevenOptions { ModelId="eleven_v3",VoiceId="voice-01",Speed=0.7m,Stability=1,Similarity=0 };
            Check(!defaults.CloudOnly && defaults.EngineFor("http")==defaults.Engine);
            var only=defaults with { CloudOnly=true,HttpEnabled=true };
            only.Save(root,defaults);
            Check(Preferences.Load(root)==only && only.EngineFor("http")=="cloud-only" &&
                only.EngineFor("render")==defaults.Engine && only.EngineFor("start")==defaults.Engine);
            defaults.Save(root,only);
            Check(!defaults.Eleven.HttpAudio && !defaults.Eleven.HttpPlay && !defaults.Eleven.HttpCache);
            options=options with { HttpAudio=true,HttpPlay=false,HttpCache=true };
            var configured=defaults with { Eleven=options };
            Check(configured.OnlyServicesChanged(defaults) && !(configured with { Port=12345 }).OnlyServicesChanged(defaults));
            configured.Save(root,defaults);
            Check(Preferences.Load(root)==configured && options.Ready);
            Check(!(options with { VoiceId="" }).Ready);
            (options with { Speed=1.20m,Stability=0,Similarity=1 }).Validate();
            foreach (var bad in new ElevenOptions[] { null!,options with { ModelId=null! },options with { VoiceId="../other" },
                options with { Speed=1.21m },options with { Speed=0.69m },options with { Similarity=-0.01m },
                options with { Stability=1.01m },options with { Speed=1.001m },options with { DayLimit=-1 },options with { MonthLimit=100000001 } })
            {
                try { (configured with { Eleven=bad }).Save(root,configured); Check(false); }
                catch (InvalidDataException) { }
            }
            Check(Preferences.Load(root)==configured);
            defaults.Save(root,configured);
            Console.WriteLine("PASS ElevenLabs defaults, separate edits, round trip, IDs, bounds and failed save");
            var custom = defaults with { CacheLimitMiB=2048, CacheDays=15, OutputHours=48, AutoCleanup=true };
            custom.Save(root,defaults);
            Check(Preferences.Load(root)==custom);
            try { defaults.Save(root,defaults); Check(false); }
            catch (IOException) { }
            try { (defaults with { OutputHours=0 }).Save(root); Check(false); }
            catch (InvalidDataException) { }
            Check(Preferences.Load(root)==custom && !Directory.EnumerateFiles(root,"*.tmp").Any());

            Parallel.For(0,20,i =>
            {
                if (i%2==0) (custom with { Volume=i }).Save(root);
                else Check(Preferences.Load(root).CacheLimitMiB==2048);
            });
            Check(!Directory.EnumerateFiles(root,"*.tmp").Any());
            Console.WriteLine("PASS settings legacy corrupt backup recovery concurrency stale-write validation");
        }
        finally { Directory.Delete(root,true); }
    }
}
