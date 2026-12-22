using System.Security.Cryptography;

// Metadata lives with the WAV on NTFS. A missing or unsupported stream always
// means "leave alone", including every file written before this feature.
static class Retention
{
    internal const string GateName = @"Local\DK-TTS-Engine-v1";
    // Keep the installed cache synchronized with older binaries in this session.
    internal static string GateFor(string directory)
    {
        string path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (path.Equals(Path.GetFullPath(Path.Combine(Preferences.Root,"cache")),StringComparison.OrdinalIgnoreCase))
            return GateName;
        return GateName+"-"+Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
    }

    const string StreamName = ":DK.TTS.Managed.v1";

    internal static bool ManagedName(string path, bool cache)
    {
        if (Path.GetExtension(path)!=".wav") return false;
        var name = Path.GetFileNameWithoutExtension(path);
        return cache ? name.Length==64 && name.All(char.IsAsciiHexDigitUpper)
                     : Guid.TryParseExact(name,"D",out _);
    }

    static bool FileError(Exception e) => e is IOException or UnauthorizedAccessException or NotSupportedException;

    // Bind the marker to the generated name and the embedded WAV checksum.
    static byte[] Marker(string path)
    {
        using var wave = File.OpenRead(path);
        wave.Seek(-32,SeekOrigin.End);
        Span<byte> digest=stackalloc byte[32];
        wave.ReadExactly(digest);
        return Marker(path,digest);
    }

    static byte[] Marker(string path, ReadOnlySpan<byte> digest)
    {
        var marker = new byte[64];
        digest.CopyTo(marker);
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path)),marker.AsSpan(32));
        return marker;
    }

    static bool Owned(string path, ReadOnlySpan<byte> verifiedDigest=default)
    {
        using var file = File.OpenRead(path+StreamName);
        if (file.Length!=64) return false;
        Span<byte> marker = stackalloc byte[64];
        file.ReadExactly(marker);
        return marker.SequenceEqual(verifiedDigest.IsEmpty ? Marker(path) : Marker(path,verifiedDigest));
    }

    internal static void Mark(string path, ReadOnlySpan<byte> digest, string destination)
    {
        try
        {
            File.WriteAllBytes(path+StreamName,Marker(destination,digest));
        }
        catch (Exception e) when (FileError(e)) { }
    }

    internal static void Touch(string path, ReadOnlySpan<byte> verifiedDigest)
    {
        try
        {
            if (Owned(path,verifiedDigest)) File.SetLastWriteTimeUtc(path,DateTime.UtcNow);
        }
        catch (Exception e) when (FileError(e)) { }
    }

    static bool Plain(FileSystemInfo item) => (item.Attributes & FileAttributes.ReparsePoint)==0;

    public static int ClearCache(string root) => Trim(root,"cache",DateTime.MaxValue,0);

    public static void Sweep(string root, Preferences options)
    {
        if (!options.AutoCleanup) return;
        options.Validate();
        DateTime now = DateTime.UtcNow;
        Trim(root,"cache",now.AddDays(-options.CacheDays),options.CacheLimitMiB*1024L*1024);
        Trim(root,"output",now.AddHours(-options.OutputHours),long.MaxValue);
    }

    static int Trim(string root, string subdir, DateTime cutoff, long limit)
    {
        var dir = new DirectoryInfo(Path.Combine(root,subdir));
        int deleted=0;
        var files = new List<FileInfo>();
        long size = 0;
        try
        {
            if (!dir.Exists || !Plain(dir) || !Plain(dir.Parent!)) return 0;
            foreach (var file in dir.EnumerateFiles("*.wav"))
            {
                if (!ManagedName(file.Name,subdir=="cache") || !Plain(file)) continue;
                try
                {
                    if (!Owned(file.FullName)) continue;
                    size+=file.Length;
                    files.Add(file);
                }
                catch (Exception e) when (FileError(e)) { }
            }
        }
        catch (Exception e) when (FileError(e)) { return 0; }

        // Do not hold the synthesis lock during the directory scan. Recheck
        // the snapshot after acquiring it so a recent hit wins over eviction.
        using var gate = new Mutex(false,GateFor(Path.Combine(root,"cache")));
        foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
        {
            if (size<=limit && file.LastWriteTimeUtc>=cutoff) break;
            try { if (!gate.WaitOne(1000)) return deleted; }
            catch (AbandonedMutexException) { }
            try
            {
                var current = new FileInfo(file.FullName);
                if (!current.Exists || !Plain(current) || !Plain(current.Directory!) ||
                    !Plain(current.Directory!.Parent!) || current.Length!=file.Length ||
                    current.LastWriteTimeUtc!=file.LastWriteTimeUtc || !Owned(file.FullName) ||
                    !Audio.Valid(file.FullName)) continue;
                using (File.Open(file.FullName,FileMode.Open,FileAccess.Read,FileShare.None)) { }
                File.Delete(file.FullName);
                size-=file.Length;
                deleted++;
            }
            catch (Exception e) when (FileError(e)) { } // Retry on the next sweep.
            finally { gate.ReleaseMutex(); }
        }
        return deleted;
    }
}
