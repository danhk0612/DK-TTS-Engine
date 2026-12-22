using System.Diagnostics;

sealed partial class Resident
{
    // Exercise the resident's local audio path without opening a listener or using a real profile.
    public static void Soak(double hours, Guid run, CancellationToken token)
    {
        if (!double.IsFinite(hours) || hours is < 0.001 or > 72)
            throw new ArgumentException("상주 시험 시간은 0.001~72시간입니다.");
        var results=Directory.CreateDirectory("results");
        string stem=Path.Combine(results.FullName,$"soak-{run:D}");
        bool Stopped() => token.IsCancellationRequested || File.Exists(stem+".stop");
        using var log=new StreamWriter(new FileStream(stem+".csv",FileMode.CreateNew,FileAccess.Write,FileShare.Read))
            { AutoFlush=true };
        log.WriteLine("utc,state,elapsedSec,intervalSec,round,pid,workerPid,requests,calls,hits,workerFailures,workingMiB,privateMiB,cpuMs,idleCpuPct,missMs,hitMs");
        var dir=Directory.CreateTempSubdirectory("dk-soak-");
        string initial=Environment.CurrentDirectory;
        var duration=TimeSpan.FromHours(hours);
        var clock=new Stopwatch();
        int round=0;
        void Finish(string state) => log.WriteLine(FormattableString.Invariant(
            $"{DateTime.UtcNow:O},{state},{clock.Elapsed.TotalSeconds:F3},,{round},{Environment.ProcessId},,,,,,,,,,,"));
        try
        {
            if (Stopped()) { Finish("stopped"); return; }
            if (File.Exists(Path.Combine(AppContext.BaseDirectory,"edition.txt")))
                Environment.CurrentDirectory=AppContext.BaseDirectory;
            using var host=new Resident(dir.FullName);
            var settings=new Settings("ppaso",2,0);
            host.Select(settings);
            using var self=Process.GetCurrentProcess();
            var worker=host.engine!.Worker!;
            var cache=new Cache(Path.Combine(dir.FullName,"cache"),host.engine.Id,_=>throw new InvalidOperationException());
            double CpuMs() => (self.TotalProcessorTime+worker.TotalProcessorTime).TotalMilliseconds;
            double previousCpu=CpuMs();
            TimeSpan previous=TimeSpan.Zero, idleStart=TimeSpan.Zero, due=TimeSpan.Zero;
            bool interrupted=false;
            clock.Start();
            while (true)
            {
                while (clock.Elapsed<due && !Stopped())
                    token.WaitHandle.WaitOne((int)Math.Clamp((due-clock.Elapsed).TotalMilliseconds,1,1000));
                if (Stopped()) { Finish("stopped"); return; }
                var at=clock.Elapsed;
                var utc=DateTime.UtcNow;
                double interval=(at-previous).TotalSeconds;
                bool gap=interval>90;
                interrupted|=gap;
                double idleMs=(at-idleStart).TotalMilliseconds;
                double idlePct=round==0 || idleMs<1000 ? 0 :
                    100*(CpuMs()-previousCpu)/(idleMs*Environment.ProcessorCount);
                round++;
                var input=new Request($"{round}번입니다.").Normalize();
                var watch=Stopwatch.StartNew();
                var first=host.RenderHttp(settings,input,false,token);
                double miss=watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                var second=host.RenderHttp(settings,input,false,token);
                double hit=watch.Elapsed.TotalMilliseconds;
                string path=cache.PathFor(input);
                if (first==null || second==null || !first.AsSpan().SequenceEqual(second) ||
                    !Audio.Valid(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(first) ||
                    host.requests!=2*round || host.calls!=round || host.hits!=round || host.failed!=0 ||
                    host.health.Failures!=0 || host.engine.Worker!=worker || worker.HasExited)
                    throw new InvalidDataException($"상주 시험 검증 실패 {round}");
                File.Delete(path);
                self.Refresh();
                worker.Refresh();
                long working=(self.WorkingSet64+worker.WorkingSet64)/1048576;
                long priv=(self.PrivateMemorySize64+worker.PrivateMemorySize64)/1048576;
                previousCpu=CpuMs();
                string state=gap ? "gap" : "sample";
                log.WriteLine(FormattableString.Invariant(
                    $"{utc:O},{state},{at.TotalSeconds:F3},{interval:F3},{round},{self.Id},{worker.Id},{host.requests},{host.calls},{host.hits},{host.health.Failures},{working},{priv},{previousCpu:F2},{idlePct:F4},{miss:F3},{hit:F3}"));
                if (at>=duration && round>=2) break;
                previous=at;
                idleStart=clock.Elapsed;
                due=at+TimeSpan.FromMinutes(1);
                if (due>duration) due=duration;
            }
            Finish(interrupted ? "completed-with-gaps" : "completed");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Finish("stopped"); }
        catch { Finish("failed"); throw; }
        finally { Environment.CurrentDirectory=initial; dir.Delete(true); }
    }
}
