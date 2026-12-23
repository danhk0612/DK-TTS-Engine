using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Security.Cryptography;

// One instance per installation, under the existing per-model install lock.
internal sealed class ModelDownload(HttpClient client,string root,IProgress<string> state,
    Func<bool> connected,Func<TimeSpan,CancellationToken,Task> delay)
{
    const int Retries=3;
    static readonly TimeSpan Idle=TimeSpan.FromSeconds(30);
    readonly HashSet<string> used=new(StringComparer.OrdinalIgnoreCase);

    public ModelDownload(HttpClient client,string root,IProgress<string> state)
        : this(client,root,state,HasNetwork,Task.Delay) { }

    // A loopback-only guest may still report GetIsNetworkAvailable() as true.
    internal static bool Usable(NetworkInterfaceType type,OperationalStatus status,IPAddress address)
    {
        if (status!=OperationalStatus.Up || type==NetworkInterfaceType.Loopback ||
            IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return false;
        if (address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetworkV6)
            return !address.IsIPv6LinkLocal;
        var bytes=address.GetAddressBytes();
        return bytes[0]!=169 || bytes[1]!=254;
    }

    static bool HasNetwork()
    {
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus!=OperationalStatus.Up || adapter.NetworkInterfaceType==NetworkInterfaceType.Loopback)
                    continue;
                try
                {
                    foreach (var ip in adapter.GetIPProperties().UnicastAddresses)
                        if (Usable(adapter.NetworkInterfaceType,adapter.OperationalStatus,ip.Address)) return true;
                }
                catch (NetworkInformationException) { } // Adapter removed during enumeration.
            }
            return false;
        }
        catch (NetworkInformationException) { return NetworkInterface.GetIsNetworkAvailable(); }
    }

    static string Part(string root,string hash)=>Path.Combine(root,"pending",hash+".part");

    internal static bool HasData(string root,string hash)
    {
        try { return new FileInfo(Part(root,hash)).Length>0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Complete(IEnumerable<string> installedHashes)
    {
        // Imports bypass Fetch. A successful import supersedes the matching partial files.
        try
        {
            string pending=Path.Combine(root,"pending");
            if (!Directory.Exists(pending) || File.GetAttributes(pending).HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (string hash in installedHashes)
                if (hash.Length==64 && hash.All(char.IsAsciiHexDigit)) used.Add(Part(root,hash));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }

        // Cleanup must not turn an already committed installation into a failure.
        foreach (string file in used)
        {
            try
            {
                if (File.Exists(file) && !File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    sealed class Temporary(string message,TimeSpan? wait=null) : IOException(message)
    {
        public TimeSpan? Wait { get; }=wait;
    }

    async Task WaitOnline(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (connected()) return;
        state.Report("네트워크 연결 대기 중 · 연결되면 자동으로 이어받습니다.");
        do { await delay(TimeSpan.FromSeconds(2),token); } while (!connected());
        state.Report("네트워크 연결 복구 · 다운로드를 계속합니다.");
    }

    public async Task Fetch(string url,string target,string hash,long size,Action<long> position,CancellationToken token)
    {
        if (size<=0 || hash.Length!=64 || !hash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("다운로드 파일 정보를 확인하세요.");
        string part=Part(root,hash);
        var dir=Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("이어받기 폴더에는 링크를 사용할 수 없습니다.");
        used.Add(part);
        int retries=0;
        bool reset=false,allowRange=true;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(part) && File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("이어받기 파일에는 링크를 사용할 수 없습니다.");
            long offset=File.Exists(part) ? new FileInfo(part).Length : 0;
            if (offset>size) { File.Delete(part); offset=0; }
            position(offset);
            if (offset<size)
            {
                await WaitOnline(token);
                try
                {
                    bool accepted=await Receive(url,part,target,hash,offset,size,allowRange,position,token);
                    if (!accepted)
                    {
                        if (reset || offset==0) throw new InvalidDataException("서버의 파일 범위 응답을 확인하세요.");
                        reset=true;
                        allowRange=false;
                        state.Report("이어서 받을 수 없어 현재 파일을 처음부터 받습니다.");
                        continue;
                    }
                }
                catch (Temporary e)
                {
                    token.ThrowIfCancellationRequested();
                    if (!connected()) continue;
                    if (retries>=Retries || e.Wait>TimeSpan.FromMinutes(2))
                        throw new IOException(e.Message+" 나중에 이어받기를 다시 시도하세요.");
                    var pause=TimeSpan.FromSeconds(2<<retries++);
                    if (e.Wait>pause) pause=e.Wait.Value;
                    state.Report($"{e.Message} {Math.Ceiling(pause.TotalSeconds)}초 후 자동 재시도 · {retries}/{Retries}");
                    await delay(pause,token);
                    continue;
                }
            }

            token.ThrowIfCancellationRequested();
            await using (var file=new FileStream(part,FileMode.Open,FileAccess.Read,FileShare.Read,81920,true))
            {
                if (file.Length==size && Convert.ToHexString(await SHA256.HashDataAsync(file,token))==hash)
                {
                    file.Position=0;
                    await using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
                    await file.CopyToAsync(output,token);
                    return;
                }
            }
            File.Delete(part);
            if (reset || offset==0) throw new InvalidDataException("파일 검증 실패 · "+Path.GetFileName(target));
            reset=true;
            state.Report("저장된 데이터가 일치하지 않아 현재 파일을 처음부터 받습니다.");
        }
    }

    async Task<bool> Receive(string url,string part,string target,string hash,long offset,long size,bool allowRange,
        Action<long> position,CancellationToken token)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,url);
        if (allowRange && offset>0) request.Headers.Range=new RangeHeaderValue(offset,null);
        string? replacement=null;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Idle);
        var ct=deadline.Token;
        try
        {
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            int code=(int)response.StatusCode;
            if (code is 408 or 429 or 500 or 502 or 503 or 504)
            {
                var retry=response.Headers.RetryAfter;
                throw new Temporary($"서버 일시 오류(HTTP {code}).",retry?.Delta ?? retry?.Date-DateTimeOffset.UtcNow);
            }
            if (code==416 && offset>0) return false;
            if (response.StatusCode==HttpStatusCode.PartialContent)
            {
                var range=response.Content.Headers.ContentRange;
                if ((!allowRange && offset>0) || range?.Unit!="bytes" || range.From!=offset || range.To!=size-1 || range.Length!=size) return false;
                state.Report("중단된 파일을 이어받고 있습니다.");
            }
            else if (code!=200) throw new InvalidDataException($"서버에서 파일을 받을 수 없습니다(HTTP {code}).");
            bool fullRestart=code==200 && offset>0;
            if (response.Content.Headers.ContentLength is long length && length!=(fullRestart ? size : size-offset))
                throw new InvalidDataException("서버의 파일 크기가 일치하지 않습니다.");
            await using var input=await response.Content.ReadAsStreamAsync(ct);
            // Do not discard a valid prefix for a broken, interrupted or corrupt full response.
            if (fullRestart)
            {
                state.Report("서버가 이어받기를 지원하지 않아 현재 파일을 처음부터 받습니다.");
                offset=0;
                position(0);
            }
            string destination=fullRestart ? Path.Combine(Path.GetDirectoryName(target)!,Path.GetRandomFileName()) : part;
            await using var output=new FileStream(destination,fullRestart ? FileMode.CreateNew :
                offset==0 ? FileMode.Create : FileMode.Open,FileAccess.Write,FileShare.None,81920,true);
            if (fullRestart) replacement=destination;
            using var digest=fullRestart ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            if (output.Length!=offset) throw new IOException("이어받기 파일이 변경됐습니다.");
            output.Position=offset;
            byte[] buffer=new byte[81920];
            while (true)
            {
                deadline.CancelAfter(Idle);
                int n;
                try { n=await input.ReadAsync(buffer,ct); }
                catch (IOException) { throw new Temporary("다운로드 연결이 끊겼습니다."); }
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (n==0)
                {
                    if (offset!=size) throw new Temporary("파일 수신이 중단됐습니다.");
                    if (replacement!=null)
                    {
                        if (Convert.ToHexString(digest!.GetHashAndReset())!=hash)
                            throw new InvalidDataException("다시 받은 파일의 검증에 실패했습니다.");
                        await output.DisposeAsync();
                        token.ThrowIfCancellationRequested();
                        File.Move(replacement,part,true);
                        replacement=null;
                    }
                    return true;
                }
                if (n>size-offset) throw new InvalidDataException("다운로드 크기 초과");
                digest?.AppendData(buffer,0,n);
                await output.WriteAsync(buffer.AsMemory(0,n),token);
                offset+=n;
                position(offset);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new Temporary("서버 응답 시간이 초과됐습니다."); }
        catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded)
        { throw new Temporary("서버 연결이 끊겼습니다."); }
        finally { if (replacement!=null) File.Delete(replacement); }
    }
}
