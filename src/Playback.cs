sealed class Playback(Action<byte[],CancellationToken>? play = null) : IDisposable
{
    internal sealed class QueueFullException() : IOException(
        "재생 대기열이 가득 찼습니다. 재생이 끝나면 다시 요청하세요.");

    internal sealed class DeviceException(IOException cause) : IOException(cause.Message,cause);

    void EnsureCapacity()
    {
        // Caller holds sync. Recheck at enqueue for direct callers and shutdown.
        if (closing) throw new IOException("재생 대기열을 사용할 수 없습니다.");
        if (queue.Count>=32) throw new QueueFullException();
    }

    public void CheckAvailable(Preferences preferences)
    {
        lock (sync) EnsureCapacity();
        if (play!=null) return;
        try { WaveDevice.Check(preferences.Device); }
        catch (IOException e) { throw new DeviceException(e); }
    }

    bool closing;
    readonly Queue<(byte[] Wave, Preferences Options, TaskCompletionSource Done)> queue = new(32);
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
            while (queue.TryDequeue(out var item)) item.Done.TrySetCanceled();
    }
    int played;
    public int Played => Volatile.Read(ref played);

    public Task Enqueue(byte[] wave, Preferences? options = null)
    {
        // One producer at a time (resident lock), one synchronous audio device.
        lock (sync)
        {
            EnsureCapacity();
            consumer ??= Task.Factory.StartNew(Drain, TaskCreationOptions.LongRunning);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Enqueue((wave, options ?? new(), done));
            Monitor.Pulse(sync);
            return done.Task;
        }
    }

    void Drain()
    {
        while (true)
        {
            using var cancel = new CancellationTokenSource();
            (byte[] wave, Preferences options, TaskCompletionSource done) item;
            lock (sync)
            {
                while (!queue.TryDequeue(out item))
                {
                    if (closing) return;
                    Monitor.Wait(sync);
                }
                active=cancel;
            }
            var (wave,options,done)=item;
            try
            {
                if (play==null) WaveDevice.Play(wave,options.Device,options.Volume,cancel.Token);
                else play(wave,cancel.Token);
                Interlocked.Increment(ref played);
                done.SetResult();
            }
            catch (OperationCanceledException) { done.TrySetCanceled(); }
            catch (Exception e) { done.SetException(e); }
            finally { lock (sync) active=null; }
        }
    }

    public void Dispose()
    {
        lock (sync) { closing=true; Monitor.Pulse(sync); }
        consumer?.GetAwaiter().GetResult();
    }
}
