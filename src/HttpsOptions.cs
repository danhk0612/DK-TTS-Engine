using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;

internal sealed record ListenAddress(string Adapter,string Address,string Label);
internal sealed record ServerCertificate(string Thumbprint,string Label);

internal sealed record HttpsOptions(string Adapter="",string Address="",string Thumbprint="")
{
    [JsonIgnore] public bool Enabled => Address!="";
    [JsonIgnore] public bool Lan => Enabled && !IPAddress.IsLoopback(IPAddress.Parse(Address));

    static bool Supported(IPAddress ip)
    {
        if (ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback)) return true;
        byte[] b=ip.GetAddressBytes();
        return b.Length==4 ? b[0]==10 || (b[0]==172 && b[1] is >=16 and <=31) ||
            (b[0]==192 && b[1]==168) : (b[0]&0xfe)==0xfc && ip.ScopeId==0;
    }

    internal HttpsOptions Validate()
    {
        if (this==new HttpsOptions()) return this;
        if (string.IsNullOrWhiteSpace(Adapter) || Adapter.Length>128 || Adapter.Any(char.IsControl) ||
            !IPAddress.TryParse(Address,out var ip) || ip.ToString()!=Address || !Supported(ip) ||
            Thumbprint is not { Length:40 } || !Thumbprint.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("HTTPS 어댑터, 루프백 또는 사설 IP, 인증서 지문을 확인하세요.");
        return this;
    }

    internal string Url(int port)
    {
        Validate();
        if (port is <1024 or >65535) throw new InvalidDataException("포트 범위는 1024~65535입니다.");
        return Enabled ? $"https://{new IPEndPoint(IPAddress.Parse(Address),port)}/" : $"http://127.0.0.1:{port}/";
    }

    internal bool Accepts(int port,bool secure,IPAddress local,IPAddress peer,string host,string? origin)
    {
        if (Enabled!=secure || !(Enabled ? IPAddress.Parse(Address) : IPAddress.Loopback).Equals(local) ||
            (Lan==IPAddress.IsLoopback(peer))) return false;
        string authority=new IPEndPoint(local,port).ToString();
        return string.Equals(host,authority,StringComparison.OrdinalIgnoreCase) &&
            (origin==null || string.Equals(origin,(secure?"https://":"http://")+authority,StringComparison.OrdinalIgnoreCase));
    }

    internal string Mode(string configured) => Lan && configured=="open" ? "key" : configured;

    internal static ListenAddress[] Addresses() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up)
            .SelectMany(n=>n.GetIPProperties().UnicastAddresses.Select(u=>u.Address)
                .Where(Supported).Select(ip=>new ListenAddress(n.Id,ip.ToString(),$"{n.Name}  ·  {ip}")))
            .OrderBy(a=>a.Label).ToArray();

    internal static bool Suitable(X509Certificate2 cert,DateTime now)
    {
        if (!cert.HasPrivateKey || cert.NotBefore>now || cert.NotAfter<=now ||
            cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(x=>x.CertificateAuthority)) return false;
        return cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().All(e=>
            e.EnhancedKeyUsages.Cast<Oid>().Any(o=>o.Value=="1.3.6.1.5.5.7.3.1"));
    }

    internal static ServerCertificate[] Certificates()
    {
        var result=new List<ServerCertificate>();
        using var store=new X509Store(StoreName.My,StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly|OpenFlags.OpenExistingOnly);
        foreach (var cert in store.Certificates)
        using (cert)
        {
            if (Suitable(cert,DateTime.Now))
                result.Add(new(cert.Thumbprint,$"{cert.GetNameInfo(X509NameType.SimpleName,false)}  ·  {cert.NotAfter:yyyy-MM-dd}  ·  {cert.Thumbprint[^12..]}"));
        }
        return result.ToArray();
    }

    internal void VerifyCertificate(X509Certificate2 cert,DateTime now)
    {
        if (!string.Equals(cert.Thumbprint,Thumbprint,StringComparison.OrdinalIgnoreCase) || !Suitable(cert,now))
            throw new IOException("선택한 서버 인증서의 유효 기간, 개인 키와 서버 인증 용도를 확인하세요.");
        if (!cert.MatchesHostname(Address,allowWildcards:false,allowCommonName:false))
            throw new IOException("인증서의 SAN에 선택한 IP 주소가 없습니다.");
    }

    internal void Check(int port)
    {
        _=Url(port);
        if (!Enabled) return;
        try
        {
            if (!Addresses().Any(a=>a.Adapter==Adapter && a.Address==Address))
                throw new IOException("선택한 어댑터에서 수신 주소를 찾지 못했습니다.");
            using var store=new X509Store(StoreName.My,StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly|OpenFlags.OpenExistingOnly);
            bool found=false;
            foreach (var cert in store.Certificates)
            using (cert)
            {
                if (!string.Equals(cert.Thumbprint,Thumbprint,StringComparison.OrdinalIgnoreCase)) continue;
                VerifyCertificate(cert,DateTime.Now);
                found=true;
            }
            if (!found) throw new IOException("로컬 컴퓨터 개인 저장소에 선택한 인증서가 없습니다.");
            HttpBinding.Check(new IPEndPoint(IPAddress.Parse(Address),port),Thumbprint);
        }
        catch (Exception e) when (e is CryptographicException or NetworkInformationException or UnauthorizedAccessException)
        { throw new IOException("HTTPS 어댑터와 인증서 저장소를 확인할 수 없습니다.",e); }
    }
}

// Query one HTTP_SERVICE_CONFIG_SSL_SET. Never register or change an OS binding.
internal static class HttpBinding
{
    [StructLayout(LayoutKind.Sequential)]
    struct Query { public int Type; public IntPtr Socket; public uint Token; }
    [StructLayout(LayoutKind.Sequential)]
    struct Binding
    {
        public IntPtr Socket;
        public uint Length;
        public IntPtr Hash;
        public Guid App;
        public IntPtr Store;
    }

    [DllImport("httpapi.dll")] static extern uint HttpInitialize(uint version,uint flags,IntPtr reserved);
    [DllImport("httpapi.dll")] static extern uint HttpTerminate(uint flags,IntPtr reserved);
    [DllImport("httpapi.dll")] static extern uint HttpQueryServiceConfiguration(IntPtr handle,int id,
        ref Query input,int inputSize,IntPtr output,int size,out int required,IntPtr overlapped);

    internal static void Check(IPEndPoint endpoint,string thumbprint)
    {
        const uint config=2;
        uint error=HttpInitialize(2,config,IntPtr.Zero);
        if (error!=0) throw new IOException($"HTTP.sys 조회 초기화 실패 ({error})");
        IntPtr socket=IntPtr.Zero,output=IntPtr.Zero;
        try
        {
            var bytes=endpoint.Serialize();
            socket=Marshal.AllocHGlobal(bytes.Size);
            for (int i=0;i<bytes.Size;i++) Marshal.WriteByte(socket,i,bytes[i]);
            var query=new Query { Socket=socket };
            uint Read(int size,out int length) => HttpQueryServiceConfiguration(IntPtr.Zero,1,ref query,
                Marshal.SizeOf<Query>(),output,size,out length,IntPtr.Zero);
            error=Read(0,out int size);
            if (error is 2 or 1168) throw new IOException("이 IP와 포트에 등록된 HTTP.sys 인증서 바인딩이 없습니다.");
            if (error!=122 || size<Marshal.SizeOf<Binding>() || size>1048576)
                throw new IOException($"선택한 IP와 포트의 HTTP.sys 인증서 바인딩 및 조회 권한을 확인하세요. ({error})");
            output=Marshal.AllocHGlobal(size);
            error=Read(size,out int actual);
            if (error!=0 || actual<Marshal.SizeOf<Binding>()) throw new IOException($"HTTP.sys 바인딩 조회 실패 ({error})");
            var binding=Marshal.PtrToStructure<Binding>(output);
            if (binding.Length!=20 || binding.Hash==IntPtr.Zero ||
                (binding.Store!=IntPtr.Zero && !string.Equals(Marshal.PtrToStringUni(binding.Store),"MY",StringComparison.OrdinalIgnoreCase)))
                throw new IOException("HTTP.sys에 로컬 컴퓨터 개인 저장소의 인증서가 필요합니다.");
            byte[] hash=new byte[20];
            Marshal.Copy(binding.Hash,hash,0,hash.Length);
            if (!string.Equals(Convert.ToHexString(hash),thumbprint,StringComparison.OrdinalIgnoreCase))
                throw new IOException("HTTP.sys에 연결된 인증서가 선택한 인증서와 다릅니다.");
        }
        finally
        {
            Marshal.FreeHGlobal(output);
            Marshal.FreeHGlobal(socket);
            HttpTerminate(config,IntPtr.Zero);
        }
    }
}
