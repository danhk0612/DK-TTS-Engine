using System.ComponentModel;
using System.Runtime.InteropServices;

internal enum CloudService { ElevenLabs, OpenAI, DkHttp, DkLocal }

internal static class ServiceKeyStore
{
    const int Generic=1, LocalMachine=2, NotFound=1168, MaxChars=1280;

    // CREDENTIALW. A generic credential with local persistence belongs to this Windows user.
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Credential
    {
        public int Flags,Type;
        public string TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int Size;
        public IntPtr Blob;
        public int Persist,AttributeCount;
        public IntPtr Attributes,TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredRead(string target,int type,int flags,out IntPtr credential);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredWrite(ref Credential credential,int flags);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredDelete(string target,int type,int flags);
    [DllImport("advapi32.dll")]
    static extern void CredFree(IntPtr credential);

    static string Target(CloudService service) => $"DK TTS Engine/{service}/ApiKey";

    internal static bool IsValid(string key) =>
        key.Length is > 0 and <= MaxChars && key.All(c=>c is >= '!' and <= '~');

    internal static bool Exists(CloudService service) => Lookup(service,false)!=null;
    internal static string? Read(CloudService service) => Lookup(service,true)?.Key;
    internal static (string Key,long Stamp)? ReadVersioned(CloudService service) => Lookup(service,true);

    static (string Key,long Stamp)? Lookup(CloudService service,bool includeKey)
    {
        if (!CredRead(Target(service),Generic,0,out var pointer))
        {
            int error=Marshal.GetLastWin32Error();
            if (error==NotFound) return null;
            throw new Win32Exception(error);
        }
        try
        {
            if (!includeKey) return ("",0);
            var item=Marshal.PtrToStructure<Credential>(pointer);
            if (item.Blob==IntPtr.Zero || item.Size is <= 0 or > MaxChars*2 || item.Size%2!=0)
                throw new InvalidDataException();
            string key=Marshal.PtrToStringUni(item.Blob,item.Size/2);
            long stamp=((long)item.LastWritten.dwHighDateTime<<32) | (uint)item.LastWritten.dwLowDateTime;
            return IsValid(key) && stamp>0 ? (key,stamp) : throw new InvalidDataException();
        }
        finally { CredFree(pointer); }
    }

    internal static void Save(CloudService service,string key)
    {
        if (!IsValid(key)) throw new InvalidDataException();
        var item=new Credential { Type=Generic,TargetName=Target(service),UserName=service.ToString(),
            Persist=LocalMachine,Size=key.Length*2,Blob=Marshal.StringToHGlobalUni(key) };
        try
        {
            if (!CredWrite(ref item,0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(item.Blob); }
    }

    internal static void Delete(CloudService service)
    {
        if (CredDelete(Target(service),Generic,0)) return;
        int error=Marshal.GetLastWin32Error();
        if (error!=NotFound) throw new Win32Exception(error);
    }
}
