using System.Net;

static class IpPolicyTests
{
    public static void Run()
    {
        static void Check(bool value) { if (!value) throw new Exception("IP policy assertion failed"); }
        static void Invalid(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Expected invalid IP input");
        }
        long now=0;
        var rate=new HttpTts.RequestWindow(()=>now);
        Check(rate.RetrySeconds(2)==0);
        now=1200;
        Check(rate.RetrySeconds(2)==0 && rate.RetrySeconds(2)==59 && rate.RetrySeconds(1)==60);
        now=60000;
        Check(rate.RetrySeconds(1)==2);
        now=61200;
        Check(rate.RetrySeconds(1)==0 && rate.RetrySeconds(0)==0);
        int admitted=0;
        Parallel.For(0,100,_=>{ if (rate.RetrySeconds(5)==0) Interlocked.Increment(ref admitted); });
        Check(admitted==5 && rate.Limited==98);
        Invalid(()=>new Preferences { HttpPerMinute=6001 }.Validate());
        var empty=IpPolicy.Parse("");
        Check(empty.Allows(IPAddress.Loopback) && empty.Allows(IPAddress.IPv6Loopback));
        Check(!empty.Allows(IPAddress.Parse("10.0.0.1")));
        IpRule[] rules=[
            new(true,true,"192.168.2.7/25","내부망"),
            new(false,true,"192.168.2.10-192.168.2.20","제외"),
            new(true,true,"192.168.2.15","중첩"),
            new(false,false,"192.168.2.23","비활성"),
            new(true,true,"2001:db8::/127","IPv6"),
            new(false,true,"::ffff:127.0.0.1","로컬 차단"),
            new(true,true,"::ffff:10.1.0.0/112","매핑"),
            new(true,true,"2001:db8::8-2001:db8::e","범위")
        ];
        var text=IpPolicy.Format(rules);
        var policy=IpPolicy.Parse(text.ReplaceLineEndings());
        Check(policy.Rules.SequenceEqual(rules) && policy.Warnings.Contains("충돌") && policy.Warnings.Contains("이 PC"));
        foreach (string ip in new[]{"192.168.2.0","192.168.2.9","192.168.2.21","192.168.2.23","192.168.2.127",
            "2001:db8::","2001:db8::1","2001:db8::8","2001:db8::e","10.1.255.255"})
            Check(policy.Allows(IPAddress.Parse(ip)));
        foreach (string ip in new[]{"192.168.2.10","192.168.2.20","192.168.2.15","192.168.2.128",
            "::ffff:192.168.2.15","2001:db8::2","2001:db8::f","127.0.0.1","10.2.0.0"})
            Check(!policy.Allows(IPAddress.Parse(ip)));
        Check(policy.Evaluate("192.168.2.15")=="차단 · 2번 규칙");
        Check(IpPolicy.Parse("allow\ton\t::/0").Allows(IPAddress.IPv6Any));
        Check(!IpPolicy.Parse("deny\ton\t0.0.0.0/0").Allows(IPAddress.Loopback));
        foreach (string value in new[]{"127.1","01.2.3.4","127.0.0.256","0x7f000001","::1%2","localhost",
            "[::1]","::/129","1.2.3.4/33","::ffff:127.0.0.1/95","10.0.0.2-10.0.0.1","::1-127.0.0.1","1.2.3.4/-1"})
            Invalid(()=>IpPolicy.Parse("allow\ton\t"+value));
        Invalid(()=>IpPolicy.Parse("allow\tbad\t127.0.0.1"));
        Invalid(()=>IpPolicy.Parse(new string(' ',32769)));
        Invalid(()=>IpPolicy.Format(Enumerable.Repeat(rules[0],257)));
        Invalid(()=>IpPolicy.Format([rules[0] with { Description="줄\n바꿈" }]));
        var dir=Directory.CreateTempSubdirectory("dk-ip-");
        try
        {
            var old=Preferences.Load(dir.FullName);
            var next=old with { IpRules=text };
            Check(next.OnlyServicesChanged(old));
            next.Save(dir.FullName,old);
            Check(Preferences.HttpSettings(dir.FullName)==next);
            File.WriteAllText(Path.Combine(dir.FullName,Preferences.SettingsFile),"{\"IpRules\":\"bad\"}");
            try { Preferences.HttpSettings(dir.FullName); throw new Exception("invalid file accepted"); }
            catch (Preferences.HttpSettingsException) { }
        }
        finally { dir.Delete(true); }
        Console.WriteLine("PASS IP defaults, priority, range edges, mapping, validation, persistence and invalid settings");
    }
}
