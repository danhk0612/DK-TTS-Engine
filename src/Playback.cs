sealed class Playback(Action<byte[],CancellationToken>? play = null) : IDisposable
{
    internal sealed class QueueFullException() : IOException(
        "재생 대기열이 가득 찼습니다. 재생이 끝나면 다시 요청하세요.");

    internal sealed class DeviceException(IOException cause) : IOException(cause.Message,cause);

    void EnsureCapacity()
    {
        // Caller holds sync. Recheck at enqueue for direct callers and shutdown.
        if (closing) throw new IOException("재생 대기열을 사용할 수 없습니다.");
        if (queue.Count+reserved>=32) throw new QueueFullException();
    }

    internal string? ReservationRoot { get; init; }

    IDisposable? Reserve()
    {
        if (play!=null && ReservationRoot==null) return null;
        try { return WaveDevice.Reserve(false,ReservationRoot); }
        catch (IOException e) { throw new DeviceException(e); }
    }

    int reserved;
    internal sealed class Reservation(Playback owner,Preferences settings,IDisposable? lease) : IDisposable
    {
        bool pending=true;
        public Task Enqueue(byte[] wave)
        {
            lock (owner.sync)
            {
                if (!pending) throw new InvalidOperationException("사용한 재생 예약입니다.");
                if (owner.closing) throw new IOException("재생 대기열을 사용할 수 없습니다.");
                var task=owner.Add(wave,settings,lease);
                pending=false;
                owner.reserved--;
                return task;
            }
        }
        public void Dispose()
        {
            lock (owner.sync)
            {
                if (!pending) return;
                pending=false;
                owner.reserved--;
                lease?.Dispose();
            }
        }
    }

    // Hold one slot and the device lease until playback takes ownership or synthesis fails.
    public Reservation CheckAvailable(Preferences preferences)
    {
        lock (sync)
        {
            EnsureCapacity();
            reserved++;
        }
        try
        {
            if (play==null)
            {
                try { WaveDevice.Check(preferences.Device); }
                catch (IOException e) { throw new DeviceException(e); }
            }
            return new Reservation(this,preferences,Reserve());
        }
        catch
        {
            lock (sync) reserved--;
            throw;
        }
    }

    bool closing;
    readonly Queue<(byte[] Wave, Preferences Options, TaskCompletionSource Done, IDisposable? Lease)> queue = new(32);
    Task? consumer;
    readonly object sync = new();
    CancellationTokenSource? active;
    public int Queued { get { lock (sync) return queue.Count; } }
    public void StopCurrent()
    {
        lock (sync) active?.Cancel();
    }
    public void Clear()
    {
        lock (sync)
            while (queue.TryDequeue(out var item))
            {
                item.Lease?.Dispose();
                item.Done.TrySetCanceled();
            }
    }
    int played;
    public int Played => Volatile.Read(ref played);

    public Task Enqueue(byte[] wave, Preferences? options = null)
    {
        lock (sync)
        {
            EnsureCapacity();
            var lease=Reserve();
            try { return Add(wave,options ?? new(),lease); }
            catch { lease?.Dispose(); throw; }
        }
    }

    Task Add(byte[] wave,Preferences options,IDisposable? lease)
    {
        consumer ??= Task.Factory.StartNew(Drain,TaskCreationOptions.LongRunning);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue((wave,options,done,lease));
        Monitor.Pulse(sync);
        return done.Task;
    }

    void Drain()
    {
        while (true)
        {
            using var cancel = new CancellationTokenSource();
            (byte[] wave, Preferences options, TaskCompletionSource done, IDisposable? lease) item;
            lock (sync)
            {
                while (!queue.TryDequeue(out item))
                {
                    if (closing) return;
                    Monitor.Wait(sync);
                }
                active=cancel;
            }
            var (wave,options,done,lease)=item;
            try
            {
                using (lease)
                {
                    if (play==null) WaveDevice.Play(wave,options.Device,options.Volume,cancel.Token);
                    else play(wave,cancel.Token);
                }
                Interlocked.Increment(ref played);
                done.SetResult();
            }
            catch (OperationCanceledException) { done.TrySetCanceled(); }
            catch (Exception e) { done.SetException(e); }
            finally { lock (sync) active=null; }
        }
    }

    internal void BeginShutdown()
    {
        lock (sync)
        {
            closing=true;
            Clear();
            active?.Cancel();
            Monitor.Pulse(sync);
        }
    }

    public void Dispose()
    {
        BeginShutdown();
        consumer?.GetAwaiter().GetResult();
    }
}
