using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

static class HttpsTests
{
    static void Check(bool ok)
    {
        if (!ok) throw new Exception("HTTPS assertion failed");
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or InvalidDataException) { return; }
        throw new Exception("Expected endpoint rejection");
    }

    public static void Run()
    {
        var loop=IPAddress.Loopback;
        var local=IPAddress.Parse("192.168.3.10");
        var remote=IPAddress.Parse("192.168.3.11");
        var plain=new HttpsOptions();
        Check(plain.Url(18765)=="http://127.0.0.1:18765/" && plain.Mode("open")=="open");
        Check(plain.Accepts(18765,false,loop,loop,"127.0.0.1:18765",null));
        Check(!plain.Accepts(18765,false,loop,remote,"127.0.0.1:18765",null));
        using var key=RSA.Create(2048);
        var req=new CertificateRequest("CN=DK-Test",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var san=new SubjectAlternativeNameBuilder();
        san.AddIpAddress(loop);
        san.AddIpAddress(local);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },true));
        var now=DateTimeOffset.UtcNow;
        using var cert=req.CreateSelfSigned(now.AddMinutes(-5),now.AddHours(1));
        var lan=new HttpsOptions("fixture",local.ToString(),cert.Thumbprint);
        Check(lan.Validate().Lan && lan.Mode("open")=="key" && lan.Mode("deny")=="deny");
        Check(lan.Url(18765)=="https://192.168.3.10:18765/");
        Check((lan with { Address="fd00::2" }).Url(18765)=="https://[fd00::2]:18765/");
        foreach (string ip in new[]{"0.0.0.0","::","*","127.1","8.8.8.8","172.32.0.1","fe80::1","::ffff:192.168.3.10"})
            Reject(()=>(lan with { Address=ip }).Validate());
        Reject(()=>(lan with { Thumbprint="xyz" }).Validate());
        string host="192.168.3.10:18765";
        Check(lan.Accepts(18765,true,local,remote,host,"https://"+host));
        Check(!lan.Accepts(18765,false,local,remote,host,null));
        Check(!lan.Accepts(18765,true,loop,remote,host,null));
        Check(!lan.Accepts(18765,true,local,remote,host,"http://"+host));
        Check(!lan.Accepts(18765,true,local,remote,"localhost:18765",null));
        lan.VerifyCertificate(cert,DateTime.Now);
        Reject(()=>lan.VerifyCertificate(cert,DateTime.Now.AddDays(1)));
        Reject(()=>(lan with { Address=remote.ToString() }).VerifyCertificate(cert,DateTime.Now));
        Reject(()=>(lan with { Thumbprint=new string('0',40) }).VerifyCertificate(cert,DateTime.Now));
        using var publicOnly=X509CertificateLoader.LoadCertificate(cert.RawData);
        Reject(()=>lan.VerifyCertificate(publicOnly,DateTime.Now));
        var temp=Directory.CreateTempSubdirectory("dk-endpoint-");
        try
        {
            var settings=new Preferences { Https=lan };
            settings.Save(temp.FullName);
            Check(Preferences.HttpSettings(temp.FullName,lan)==settings);
            Reject(()=>Preferences.HttpSettings(temp.FullName,plain));
        }
        finally { temp.Delete(true); }
        Console.WriteLine("PASS HTTPS modes, host, origin, IPv4/IPv6, SAN, expiry, key, endpoint mismatch");
        // Schannel requires a user key container. Do not persist the key or import into a store.
        byte[] pfx=cert.Export(X509ContentType.Pfx);
        try
        {
            using var temporary=X509CertificateLoader.LoadPkcs12(pfx,null,X509KeyStorageFlags.UserKeySet);
            Handshake(temporary).GetAwaiter().GetResult();
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    static async Task Handshake(X509Certificate2 cert)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token=deadline.Token;
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        using var caller=new TcpClient();
        await caller.ConnectAsync(IPAddress.Loopback,((IPEndPoint)listener.LocalEndpoint).Port,token);
        using var accepted=await listener.AcceptTcpClientAsync(token);
        using var server=new SslStream(accepted.GetStream());
        using var client=new SslStream(caller.GetStream());
        var trust=new X509ChainPolicy { TrustMode=X509ChainTrustMode.CustomRootTrust,DisableCertificateDownloads=true,
            RevocationMode=X509RevocationMode.NoCheck };
        trust.CustomTrustStore.Add(cert);
        await Task.WhenAll(server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate=cert },token),
            client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                TargetHost="127.0.0.1",CertificateChainPolicy=trust },token));
        await server.WriteAsync("OK"u8.ToArray(),token);
        byte[] reply=new byte[2];
        await client.ReadExactlyAsync(reply,token);
        Check(client.IsEncrypted && client.IsAuthenticated && reply.AsSpan().SequenceEqual("OK"u8));
        Console.WriteLine($"PASS isolated loopback {client.SslProtocol}, temporary test certificate");
    }
}
