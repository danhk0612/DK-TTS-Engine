using System.Net;
using System.Globalization;

internal sealed record IpRule(bool Allow,bool Enabled,string Address,string Description);

internal sealed class IpPolicy
{
    sealed record Interval(byte[] First,byte[] Last)
    {
        public bool Contains(byte[] address) => address.Length==First.Length &&
            address.AsSpan().SequenceCompareTo(First)>=0 && address.AsSpan().SequenceCompareTo(Last)<=0;
        public bool Overlaps(Interval other) => Contains(other.First) || other.Contains(First);
    }

    // Preferences are read for every call. Keep only the last immutable, validated policy.
    static IpPolicy? recent;
    readonly string source;
    readonly Interval[] ranges;
    public IReadOnlyList<IpRule> Rules { get; }
    public string Warnings { get; }

    static IPAddress Address(string value)
    {
        string s=value.Trim();
        if (s.Length is 0 or >45 || s.Contains('%') || s.Contains('[') || s.Contains(']'))
            throw new InvalidDataException("IPv4 또는 IPv6 주소를 입력하세요. 영역 ID는 지원하지 않습니다.");
        if (s.Contains('.') || !s.Contains(':'))
        {
            string[] parts=s[(s.LastIndexOf(':')+1)..].Split('.');
            if (parts.Length!=4 || parts.Any(p=>p.Length is 0 or >3 || (p.Length>1 && p[0]=='0') ||
                !byte.TryParse(p,NumberStyles.None,CultureInfo.InvariantCulture,out _)))
                throw new InvalidDataException("IPv4는 앞자리 0 없이 십진수 네 묶음으로 입력하세요.");
        }
        if (s.Any(c=>!char.IsAsciiHexDigit(c) && c!='.' && c!=':') || !IPAddress.TryParse(s,out var ip))
            throw new InvalidDataException("올바른 IP 주소를 입력하세요.");
        return ip;
    }

    static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    static Interval Bounds(string text)
    {
        int slash=text.IndexOf('/');
        if (slash<0)
        {
            var pair=text.Split('-',2);
            byte[] first=Normalize(Address(pair[0])).GetAddressBytes();
            byte[] last=pair.Length==1 ? first : Normalize(Address(pair[1])).GetAddressBytes();
            if (first.Length!=last.Length || first.AsSpan().SequenceCompareTo(last)>0)
                throw new InvalidDataException("범위 양끝의 주소 형식과 순서를 확인하세요.");
            return new(first,last);
        }
        var ip=Address(text[..slash]);
        if (!int.TryParse(text[(slash+1)..],NumberStyles.None,CultureInfo.InvariantCulture,out int bits))
            throw new InvalidDataException("CIDR 접두사 길이를 확인하세요.");
        if (ip.IsIPv4MappedToIPv6) bits-=96;
        byte[] lo=Normalize(ip).GetAddressBytes(),hi=(byte[])lo.Clone();
        if (bits<0 || bits>lo.Length*8) throw new InvalidDataException("CIDR 범위는 IPv4 0~32, IPv6 0~128, IPv4 매핑 주소 96~128입니다.");
        for (int i=0;i<lo.Length;i++)
        {
            int mask=255 << (8-Math.Clamp(bits-i*8,0,8));
            lo[i]=(byte)(lo[i]&mask);
            hi[i]=(byte)(hi[i]|~mask);
        }
        return new(lo,hi);
    }

    IpPolicy(string text)
    {
        source=text;
        var list=new List<IpRule>();
        var intervals=new List<Interval>();
        int conflicts=0,duplicates=0,line=0;
        foreach (string row in text.ReplaceLineEndings("\n").Split('\n'))
        {
            line++;
            if (string.IsNullOrWhiteSpace(row)) continue;
            if (list.Count>=256) throw new InvalidDataException("규칙은 최대 256개입니다.");
            var f=row.Split('\t');
            if (f.Length is <3 or >4 || f[0] is not ("allow" or "deny") || f[1] is not ("on" or "off") ||
                f.Any(v=>v.Any(char.IsControl)) || (f.Length==4 && f[3].Length>120))
                throw new InvalidDataException($"{line}행의 탭 구분 형식과 설명 길이(120자)를 확인하세요.");
            var rule=new IpRule(f[0]=="allow",f[1]=="on",f[2].Trim(),f.Length==4 ? f[3] : "");
            Interval range;
            try { range=Bounds(rule.Address); }
            catch (InvalidDataException e) { throw new InvalidDataException($"{line}행 · {e.Message}",e); }
            if (rule.Enabled)
                for (int i=0;i<list.Count;i++)
                    if (list[i].Enabled && range.Overlaps(intervals[i]))
                    {
                        if (rule.Allow!=list[i].Allow) conflicts++;
                        else duplicates++;
                    }
            list.Add(rule);
            intervals.Add(range);
        }
        Rules=list.AsReadOnly();
        ranges=intervals.ToArray();
        Warnings=conflicts+duplicates==0 ? "" : $"허용·차단 충돌 {conflicts}쌍, 같은 동작 중첩 {duplicates}쌍 · 차단 우선";
        if (!Allows(IPAddress.Loopback)) Warnings=("이 PC의 HTTP 호출도 차단됩니다. "+Warnings).Trim();
    }

    public static IpPolicy Parse(string text)
    {
        if (text==null || text.Length>32768) throw new InvalidDataException("IP 규칙은 최대 32,768자입니다.");
        var current=Volatile.Read(ref recent);
        if (current?.source==text) return current;
        var result=new IpPolicy(text);
        Volatile.Write(ref recent,result);
        return result;
    }

    public static string Format(IEnumerable<IpRule> rules)
    {
        var rows=new List<string>();
        foreach (var rule in rules)
        {
            if (rule.Address.ReplaceLineEndings("\n").Contains('\n') || rule.Description.ReplaceLineEndings("\n").Contains('\n') ||
                rule.Address.Contains('\t') || rule.Description.Contains('\t'))
                throw new InvalidDataException("주소와 설명에 탭이나 줄바꿈을 넣을 수 없습니다.");
            rows.Add(string.Join('\t',rule.Allow?"allow":"deny",rule.Enabled?"on":"off",rule.Address.Trim(),rule.Description));
        }
        var text=string.Join('\n',rows);
        Parse(text);
        return text;
    }

    (bool Allowed,int Number) Match(IPAddress ip)
    {
        ip=Normalize(ip);
        byte[] key=ip.GetAddressBytes();
        int allow=0;
        for (int i=0;i<Rules.Count;i++)
        {
            if (!Rules[i].Enabled || !ranges[i].Contains(key)) continue;
            if (!Rules[i].Allow) return (false,i+1);
            if (allow==0) allow=i+1;
        }
        return (allow!=0 || IPAddress.IsLoopback(ip),allow);
    }
    public bool Allows(IPAddress ip) => Match(ip).Allowed;
    public string Evaluate(string ip)
    {
        var (allowed,number)=Match(Address(ip));
        return (allowed?"허용":"차단")+" · "+(number==0?"기본 정책":$"{number}번 규칙");
    }
}
