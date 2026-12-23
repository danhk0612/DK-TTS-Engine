internal static class PcmPlaybackTests
{
    static readonly TimeSpan Limit=TimeSpan.FromSeconds(5);
    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    sealed class Output : IPcmOutput
    {
        internal readonly List<byte[]> Blocks=new();
        internal int Drains,Disposals;
        internal Func<CancellationToken,Task>? OnWrite,OnDrain;

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> pcm,CancellationToken token)
        {
            Check(Disposals==0 && Drains==0,"write after cleanup");
            Blocks.Add(pcm.ToArray());
            if (OnWrite!=null) await OnWrite(token);
        }

        public async ValueTask DrainAsync(CancellationToken token)
        {
            Check(Disposals==0,"drain after cleanup");
            Drains++;
            if (OnDrain!=null) await OnDrain(token);
        }

        public void Dispose() => Disposals++;
    }

    static void Check(bool condition,string reason)
    {
        if (!condition) throw new Exception("PCM playback: "+reason);
    }

    static async Task Expect<T>(Task task,string? message=null) where T : Exception
    {
        try { await task.WaitAsync(Limit); }
        catch (T error) when (message==null || error.Message==message) { return; }
        throw new Exception("Expected "+typeof(T).Name);
    }

    public static void Run() => Task.Run(Verify).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();

    static async Task CheckReservations()
    {
        var folder=Directory.CreateTempSubdirectory("dk-output-");
        try
        {
            string root=folder.FullName;
            static void Denied<T>(Action attempt) where T:Exception
            {
                try { attempt(); }
                catch (T) { return; }
                throw new Exception("Expected "+typeof(T).Name);
            }
            void Preview() { using var handle=WaveDevice.Reserve(true,root); }
            var started=Signal();
            using var player=new Playback((wave,token)=>{
                if (wave[0]==1)
                {
                    started.TrySetResult();
                    if (!token.WaitHandle.WaitOne(Limit)) throw new TimeoutException();
                    token.ThrowIfCancellationRequested();
                }
                if (wave[0]==3) throw new IOException("fake output");
            }) { ReservationRoot=root };
            using (WaveDevice.Reserve(true,root))
            {
                Denied<Playback.DeviceException>(()=>{ using var handle=player.CheckAvailable(new()); });
                Denied<Playback.DeviceException>(()=>{ _=player.Enqueue([2]); });
                Denied<WaveDevice.BusyException>(Preview);
                Check(player.Queued==0,"busy queue");
            }
            Task active;
            using (var first=player.CheckAvailable(new()))
            {
                Denied<WaveDevice.BusyException>(Preview);
                active=first.Enqueue([1]);
            }
            await started.Task.WaitAsync(Limit);
            Denied<WaveDevice.BusyException>(Preview);
            using (var last=player.CheckAvailable(new()))
            {
                for (int i=0;i<31;i++) _=player.Enqueue([2]);
                Denied<Playback.QueueFullException>(()=>{ _=player.Enqueue([2]); });
                var accepted=last.Enqueue([2]);
                Check(player.Queued==32,"reserved final slot");
                Denied<InvalidOperationException>(()=>{ _=last.Enqueue([2]); });
                player.Clear();
                await Expect<OperationCanceledException>(accepted);
            }
            var queued=player.Enqueue([2]);
            player.Clear();
            await Expect<OperationCanceledException>(queued);
            Denied<WaveDevice.BusyException>(Preview);
            player.StopCurrent();
            await Expect<OperationCanceledException>(active);
            Preview();
            await Expect<IOException>(player.Enqueue([3]),"fake output");
            Preview();
            await player.Enqueue([2]).WaitAsync(Limit);
            Preview();
            Console.WriteLine("PASS preview and resident exclusion, preflight, queue clear, cancel and error release");
        }
        finally { folder.Delete(true); }
    }

    static async Task Verify()
    {
        await CheckReservations();
        const int block=1920; // 40 ms at 24 kHz mono PCM16
        Check(PcmPlayback.BlockSize==block,"block duration");
        var sample=Enumerable.Range(0,block*3+18).Select(i=>(byte)(i%251)).ToArray();
        var audio=new Audio(24000,sample);
        int requests=0;
        async Task<Audio> Receive(Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> push,CancellationToken ct)
        {
            requests++;
            await push(sample,ct);
            return audio;
        }
        await Expect<IOException>(PcmPlayback.RunAsync(()=>throw new IOException("open"),Receive,default),"open");
        Check(requests==0,"request sent with missing device");

        var first=Signal();
        var finish=Signal();
        var output=new Output();
        int starts=0;
        var run=PcmPlayback.RunAsync(()=>output,async (push,ct)=>{
            await push(sample.AsMemory(0,2),ct);
            await push(sample.AsMemory(2,block-2),ct);
            await finish.Task.WaitAsync(Limit,ct);
            await push(sample.AsMemory(block),ct);
            return audio;
        },default,()=>{ starts++; first.TrySetResult(); });
        await first.Task.WaitAsync(Limit);
        Check(!run.IsCompleted && output.Blocks.Count==1 && output.Blocks[0].Length==block,"start before EOF");
        finish.SetResult();
        var result=await run.WaitAsync(Limit);
        Check(result==audio && starts==1 && output.Drains==1 && output.Disposals==1,"normal cleanup");
        Check(output.Blocks.Select(b=>b.Length).SequenceEqual(new[]{block,block,block,18}) &&
            output.Blocks.SelectMany(b=>b).SequenceEqual(sample),"block order or partial tail");
        Console.WriteLine("PASS PCM preflight, first 40 ms before EOF, fragmented input, order, partial tail and drain");

        foreach (string point in new[]{"receive","write","drain"})
        {
            using var stop=new CancellationTokenSource();
            var reached=Signal();
            var device=new Output();
            bool interrupted=false;
            async Task Stall(CancellationToken ct)
            {
                reached.TrySetResult();
                try { await Task.Delay(Limit,ct); }
                catch (OperationCanceledException) { interrupted=true; throw; }
                throw new TimeoutException("PCM "+point);
            }
            if (point=="write") device.OnWrite=Stall;
            if (point=="drain") device.OnDrain=Stall;
            Audio? retained=null;
            var pending=PcmPlayback.RunAsync(()=>device,async (push,ct)=>{
                if (point!="receive") return await Receive(push,ct);
                await push(sample.AsMemory(0,block),ct);
                await Stall(ct);
                return audio;
            },stop.Token,received:value=>retained=value);
            await reached.Task.WaitAsync(Limit);
            stop.Cancel();
            await Expect<OperationCanceledException>(pending);
            if (point=="drain") Check(retained==audio,"completed audio discarded on drain cancel");
            if (point=="receive") Check(retained==null,"partial audio retained");
            Check(interrupted && device.Disposals==1 && device.Drains==(point=="drain" ? 1 : 0),"cancel "+point);
            Check(point=="drain" ? device.Blocks.Count==4 : point=="write" ? device.Blocks.Count==1 :
                device.Blocks.Count<=1,"late output "+point);
        }
        Audio? complete=null;
        var broken=new Output { OnDrain=_=>Task.FromException(new IOException("drain fault")) };
        int before=requests;
        await Expect<IOException>(PcmPlayback.RunAsync(()=>broken,Receive,default,received:value=>complete=value),"drain fault");
        Check(complete==audio && requests==before+1,"retain complete audio on device failure");
        Console.WriteLine("PASS PCM cancellation while receiving, queued write and drain, no extra output");

        foreach (bool failDevice in new[]{false,true})
        {
            var writing=Signal();
            var receiving=Signal();
            bool canceled=false;
            async Task Block(CancellationToken ct)
            {
                try { await Task.Delay(Limit,ct); }
                catch (OperationCanceledException) { canceled=true; throw; }
                throw new TimeoutException("PCM fault did not cancel peer");
            }
            var device=new Output { OnWrite=async ct=>{
                writing.TrySetResult();
                if (!failDevice) await Block(ct);
                await receiving.Task.WaitAsync(Limit,ct);
                throw new IOException("device");
            }};
            var failed=PcmPlayback.RunAsync(()=>device,async (push,ct)=>{
                await push(sample,ct);
                receiving.TrySetResult();
                if (failDevice) await Block(ct);
                await writing.Task.WaitAsync(Limit,ct);
                throw new IOException("network");
            },default);
            await Expect<IOException>(failed,failDevice ? "device" : "network");
            Check(canceled && device.Disposals==1 && device.Drains==0 && device.Blocks.Count==1,"peer failure");
        }
        var recovered=new Output();
        await PcmPlayback.RunAsync(()=>recovered,Receive,default).WaitAsync(Limit);
        Check(recovered.Disposals==1 && recovered.Drains==1 &&
            recovered.Blocks.SelectMany(b=>b).SequenceEqual(sample),"recovery");
        Console.WriteLine("PASS PCM mutual cancellation on transport/device failure and fresh session recovery");
    }
}
