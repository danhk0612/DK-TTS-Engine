using System.Security.Cryptography;

record Request(string Text, float Speed = 1, int Speaker = 0)
{
    public Request Normalize()
    {
        string s = Text.ReplaceLineEndings("\n").Trim();
        if (s.Length is < 1 or > 100 || !s.Any(char.IsLetterOrDigit) || s.Any(c => char.IsControl(c) && c != '\n'))
            throw new ArgumentException("문자 또는 숫자를 포함한 1~100자만 지원합니다.");
        if (!(Speed >= 0.5f && Speed <= 2) || Speaker < 0) throw new ArgumentException("속도 또는 화자 오류");
        return this with { Text = s };
    }
}

record Audio(int Rate, byte[] Pcm)
{
    public double Seconds => Pcm.Length / (2d * Rate);
    public void Write(string path)
    {
        using var stream = new FileStream(path, FileMode.CreateNew);
        WriteTo(stream);
    }

    public byte[] ToWave()
    {
        using var stream = new MemoryStream(Pcm.Length+84);
        WriteTo(stream);
        return stream.ToArray();
    }

    internal byte[] WriteTo(Stream stream)
    {
        using var w = new BinaryWriter(stream,System.Text.Encoding.UTF8,leaveOpen:true);
        w.Write("RIFF"u8); w.Write(Pcm.Length + 76); w.Write("WAVEfmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate);
        w.Write(Rate*2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(Pcm.Length); w.Write(Pcm);
        w.Write("hash"u8); w.Write(32); w.Flush();
        w.BaseStream.Position = 0;
        byte[] digest=SHA256.HashData(w.BaseStream);
        w.Write(digest);
        w.Flush();
        return digest;
    }

    public static bool Valid(string path) => ReadValid(path)!=null;

    public static byte[]? ReadValid(string path)
    {
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        return Valid(bytes) ? bytes : null;
    }

    public static bool Valid(byte[] bytes)
    {
        return bytes.Length > 84 && bytes.Length % 2 == 0 &&
            BitConverter.ToInt32(bytes,4) == bytes.Length-8 &&
            BitConverter.ToInt32(bytes,24) is >= 8000 and <= 96000 &&
            BitConverter.ToInt32(bytes,40) == bytes.Length-84 &&
            bytes.AsSpan(44,bytes.Length-84).ContainsAnyExcept((byte)0) &&
            SHA256.HashData(bytes.AsSpan(0,bytes.Length-32)).AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length-32));
    }
}
