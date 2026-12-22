using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

static class WaveDevice
{
    const string Winmm = "winmm.dll";
    const uint Mapper = uint.MaxValue;
    const int DataOffset = 44;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Caps
    {
        public ushort Manufacturer, Product;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Formats;
        public ushort Channels, Reserved;
        public uint Support;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct Format
    {
        public ushort Tag, Channels;
        public uint Rate, BytesPerSecond;
        public ushort BlockAlign, Bits, Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Header
    {
        public IntPtr Data;
        public uint Length, Recorded;
        public UIntPtr User;
        public uint Flags, Loops;
        public IntPtr Next;
        public UIntPtr Reserved;
    }

    [DllImport(Winmm)] static extern uint waveOutGetNumDevs();
    [DllImport(Winmm, ExactSpelling = true)] static extern uint waveOutGetDevCapsW(UIntPtr id, out Caps caps, uint size);
    [DllImport(Winmm)] static extern uint waveOutOpen(out IntPtr handle, uint id, ref Format format, IntPtr callback, UIntPtr instance, uint flags);
    [DllImport(Winmm)] static extern uint waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport(Winmm)] static extern uint waveOutWrite(IntPtr handle, IntPtr header, uint size);
    [DllImport(Winmm)] static extern uint waveOutReset(IntPtr handle);
    [DllImport(Winmm)] static extern uint waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport(Winmm)] static extern uint waveOutClose(IntPtr handle);

    static IEnumerable<(uint Id, string Name)> Devices()
    {
        uint count = waveOutGetNumDevs();
        for (uint id = 0; id < count; id++)
            if (waveOutGetDevCapsW(id, out var caps, (uint)Marshal.SizeOf<Caps>()) == 0)
                yield return (id, caps.Name);
    }

    internal static string[] AllNames() => Devices().Select(d=>d.Name).ToArray();
    public static string[] Names() => AllNames().Distinct().ToArray();

    static uint Resolve(string device)
    {
        if (waveOutGetNumDevs() == 0) throw new IOException("Windows 오디오 출력 장치가 없습니다.");
        return Match(device,Devices());
    }

    internal static uint Match(string device,IEnumerable<(uint Id,string Name)> devices)
    {
        if (device == "") return Mapper;
        uint? found=null;
        foreach (var entry in devices)
        {
            if (entry.Name!=device) continue;
            if (found.HasValue)
                throw new IOException("같은 이름의 출력 장치가 여러 개입니다. Windows 기본 장치 또는 다른 장치를 선택하세요.");
            found=entry.Id;
        }
        return found ?? throw new IOException("선택한 오디오 출력 장치를 찾을 수 없습니다.");
    }

    public static void Check(string device) => Resolve(device);

    // Audio.Write uses a fixed 44-byte PCM header followed by data and a hash chunk.
    public static byte[] Scale(byte[] wave, int volume)
    {
        if (volume is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volume));
        if (wave.Length < DataOffset || !wave.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !wave.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8) || BitConverter.ToInt32(wave, 16) != 16 ||
            BitConverter.ToUInt16(wave, 20) != 1 || BitConverter.ToUInt16(wave, 22) != 1 ||
            BitConverter.ToUInt16(wave, 34) != 16 || !wave.AsSpan(36, 4).SequenceEqual("data"u8) ||
            BitConverter.ToInt32(wave, 24) is < 8000 or > 96000)
            throw new InvalidDataException("PCM16 모노 WAV 형식 오류");
        int length = BitConverter.ToInt32(wave, 40);
        if (length <= 0 || length % 2 != 0 || length > wave.Length - DataOffset)
            throw new InvalidDataException("PCM 데이터 길이 오류");

        byte[] copy = (byte[])wave.Clone();
        if (volume == 100) return copy;
        var pcm = copy.AsSpan(DataOffset, length);
        for (int i = 0; i < pcm.Length; i += 2)
        {
            int sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]);
            BinaryPrimitives.WriteInt16LittleEndian(pcm[i..], (short)(sample * volume / 100));
        }
        var tail = copy.AsSpan(DataOffset + length);
        if (tail.Length == 40 && tail[..4].SequenceEqual("hash"u8))
            SHA256.HashData(copy.AsSpan(0, copy.Length - 32), tail[8..]);
        return copy;
    }

    static void Require(uint code)
    {
        if (code != 0) throw new IOException($"오디오 장치 재생 실패 (WinMM {code})");
    }

    public static void Play(byte[] wave, string device, int volume, CancellationToken token=default)
    {
        uint id = Resolve(device);
        byte[] copy = Scale(wave, volume);
        uint rate = BitConverter.ToUInt32(copy, 24);
        int length = BitConverter.ToInt32(copy, 40);
        var format = new Format { Tag = 1, Channels = 1, Rate = rate, BytesPerSecond = rate * 2, BlockAlign = 2, Bits = 16 };
        uint size = (uint)Marshal.SizeOf<Header>();
        int flags = Marshal.OffsetOf<Header>(nameof(Header.Flags)).ToInt32();
        Require(waveOutOpen(out var handle, id, ref format, IntPtr.Zero, UIntPtr.Zero, 0));
        IntPtr header = IntPtr.Zero;
        bool prepared = false;
        try
        {
            // Keep the header and PCM at stable addresses until the driver releases them.
            header = Marshal.AllocHGlobal(checked((int)size + length));
            var data = header + (int)size;
            Marshal.Copy(copy, DataOffset, data, length);
            Marshal.StructureToPtr(new Header { Data = data, Length = (uint)length }, header, false);
            Require(waveOutPrepareHeader(handle, header, size));
            prepared = true;
            token.ThrowIfCancellationRequested();
            Require(waveOutWrite(handle, header, size));
            long deadline = (long)length * 1000 / (2 * rate) + 5000;
            var timer = Stopwatch.StartNew();
            while ((Marshal.ReadInt32(header, flags) & 1) == 0) // WHDR_DONE
            {
                if (timer.ElapsedMilliseconds >= deadline) throw new IOException("오디오 재생 시간 초과");
                token.ThrowIfCancellationRequested();
                Thread.Sleep(10);
            }
        }
        finally
        {
            uint release = 0;
            if (prepared)
            {
                waveOutReset(handle);
                release = waveOutUnprepareHeader(handle, header, size);
            }
            uint close = waveOutClose(handle);
            // A faulty driver may still own the buffer. Never free memory it could be reading.
            if (release == 0 && header != IntPtr.Zero) Marshal.FreeHGlobal(header);
            Require(release);
            Require(close);
        }
    }
}
