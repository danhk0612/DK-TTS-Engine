using System.Diagnostics;
using System.Text.Json;

sealed class WorkerUnavailable(string message,Exception? cause=null) : IOException(message,cause);

sealed class WorkerHealth
{
    public int Failures, Recoveries;
    public string? LastFailure;
    public long RetryAfter;
}

// Calls are serialized by Resident. A timed-out transport is never reused.
sealed class PpasoWorker(Func<Process> launch, WorkerHealth health, int loadMs=15000, int renderMs=20000) : IDisposable
{
    public Process? Child { get; private set; }

    public static Process Start(int threads, string? folder=null) =>
        Process.Start(new ProcessStartInfo(Path.Combine(folder ?? Environment.CurrentDirectory,"ppaso/local/python/python.exe"),$"-B -X utf8 ppaso/worker.py {threads}") {
            WorkingDirectory=folder ?? Environment.CurrentDirectory,
            UseShellExecute=false, RedirectStandardInput=true, RedirectStandardOutput=true, CreateNoWindow=true
        }) ?? throw new IOException("Ppaso 실행 실패");

    static T Bounded<T>(Func<T> operation, int milliseconds, CancellationToken token)
    {
        var task = Task.Run(operation);
        try { return task.WaitAsync(TimeSpan.FromMilliseconds(milliseconds),token).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    public void Prepare(CancellationToken token=default) => Execute(null,token);
    public byte[] Generate(string text, float speed=1, CancellationToken token=default) =>
        Execute(JsonSerializer.Serialize(new object[]{text,speed}),token);

    byte[] Execute(string? text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Environment.TickCount64 < health.RetryAfter)
            throw new WorkerUnavailable("Ppaso 연속 장애로 잠시 후 재시도하세요.");
        bool recovering = health.RetryAfter!=0;
        for (int attempt=0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            string phase="load";
            try
            {
                if (Child is { HasExited:true }) throw new EndOfStreamException();
                if (Child==null)
                {
                    var child = Child = launch();
                    Bounded(() =>
                    {
                        byte[] hello=new byte[2];
                        child.StandardOutput.BaseStream.ReadExactly(hello);
                        if (!hello.AsSpan().SequenceEqual("OK"u8)) throw new IOException();
                        return true;
                    },loadMs,token);
                }
                phase="render";
                var active=Child;
                byte[] pcm=text==null ? [] : Bounded(() => Exchange(active,text),renderMs,token);
                if (recovering) health.Recoveries++;
                health.RetryAfter=0;
                return pcm;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Discard any outstanding read and its late reply before reusing the protocol.
                Close(true);
                throw;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                Close(true);
                token.ThrowIfCancellationRequested();
                health.Failures++;
                health.LastFailure=phase+(ex is TimeoutException ? "-timeout" : "-transport");
                if (attempt!=0)
                {
                    health.RetryAfter=Environment.TickCount64+10000;
                    throw new WorkerUnavailable("Ppaso 응답 실패. 10초 후 다시 시도하세요.",ex);
                }
                recovering=true;
            }
        }
    }

    static byte[] Exchange(Process child, string text)
    {
        child.StandardInput.WriteLine(text);
        child.StandardInput.Flush();
        var stream=child.StandardOutput.BaseStream;
        Span<byte> header=stackalloc byte[4];
        stream.ReadExactly(header);
        int size=BitConverter.ToInt32(header);
        // Zero is a normal rejection by the model. Retrying cannot fix the input.
        if (size==0) throw new InvalidDataException("Ppaso 합성 실패 또는 길이 초과");
        if (size is < 0 or > 10000000 || size%2!=0) throw new IOException("PCM 응답 오류");
        var data=new byte[size];
        stream.ReadExactly(data);
        return data;
    }

    void Close(bool abort)
    {
        if (Child is not {} child) return;
        if (!abort && !child.HasExited)
        {
            try { child.StandardInput.Close(); } catch (IOException) { }
        }
        if (!child.HasExited && (abort || !child.WaitForExit(1500)))
        {
            try { child.Kill(entireProcessTree:true); }
            catch (InvalidOperationException) when (child.HasExited) { }
            if (!child.WaitForExit(2000)) throw new IOException("Ppaso 종료 시간 초과");
        }
        child.Dispose();
        Child=null;
    }

    public void Dispose() => Close(false);
}
