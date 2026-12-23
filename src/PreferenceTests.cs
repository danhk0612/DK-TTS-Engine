static class PreferenceTests
{
    public static void Run()
    {
        static void Check(bool condition)
        {
            if (!condition) throw new Exception("설정 복구 회귀 검사 실패");
        }

        var root = Directory.CreateTempSubdirectory("dk-settings-").FullName;
        string path = Path.Combine(root,"settings.json");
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
