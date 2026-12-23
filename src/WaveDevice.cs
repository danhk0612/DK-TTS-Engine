using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

static class WaveDevice
{
    internal sealed class BusyException(bool preview,IOException cause) : IOException(
        preview ? "상주 엔진 또는 다른 시험 재생이 끝난 뒤 다시 시도하세요."
            : "시험 재생 중입니다. 재생이 끝난 뒤 다시 요청하세요.",cause);

    // Sharing modes are enforced across processes and survive async thread changes.
    // Keep the empty file in place. Only live handles represent reservations.
    internal static IDisposable Reserve(bool preview,string? root=null)
    {
        root ??= Preferences.Root;
        try
        {
            Directory.CreateDirectory(root);
            return File.OpenHandle(Path.Combine(root,"playback.lock"),FileMode.OpenOrCreate,
                FileAccess.ReadWrite,preview ? FileShare.None : FileShare.ReadWrite);
        }
        catch (IOException e) when ((e.HResult & 0xffff)==32) { throw new BusyException(preview,e); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException("재생 상태를 확인할 수 없습니다. 사용자 설정 폴더 권한을 확인하세요.",e);
        }
    }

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

    internal static string OutputLabel(string device,string[] names)
    {
        if (device=="") return names.Length==0 ? "검색된 출력 장치 없음" : "Windows 기본 장치";
        return names.Count(name=>name==device) switch {
            0 => $"[미연결] {device}",
            1 => device=="Windows 기본 장치" ? $"[장치] {device}" : device,
            _ => $"[동명] {device}"
        };
    }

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
        AdjustVolume(pcm,volume);
        var tail = copy.AsSpan(DataOffset + length);
        if (tail.Length == 40 && tail[..4].SequenceEqual("hash"u8))
            SHA256.HashData(copy.AsSpan(0, copy.Length - 32), tail[8..]);
        return copy;
    }

    static void AdjustVolume(Span<byte> pcm,int volume)
    {
        for (int i = 0; i < pcm.Length; i += 2)
        {
            int sample = BinaryPrimitives.ReadInt16LittleEndian(pcm[i..]);
            BinaryPrimitives.WriteInt16LittleEndian(pcm[i..], (short)(sample * volume / 100));
        }
    }

    public static IPcmOutput OpenStream(string device,int volume) => new StreamingOutput(device,volume);

    // Write, drain and dispose are serialized by the playback loop. Keep one device
    // open across chunks and bound queued audio to four 40 ms PCM16 buffers.
    sealed class StreamingOutput : IPcmOutput
    {
        const int Rate=ElevenPcm.SampleRate, BlockSize=PcmPlayback.BlockSize, Capacity=4;
        static readonly int HeaderSize=Marshal.SizeOf<Header>();
        static readonly int FlagsOffset=Marshal.OffsetOf<Header>(nameof(Header.Flags)).ToInt32();
        readonly Queue<IntPtr> pending=new(Capacity);
        readonly byte[] scratch=new byte[BlockSize];
        readonly int volume;
        IntPtr handle;

        public StreamingOutput(string device,int volume)
        {
            if (volume is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(volume));
            this.volume=volume;
            var format=new Format { Tag=1,Channels=1,Rate=Rate,BytesPerSecond=Rate*2,BlockAlign=2,Bits=16 };
            Require(waveOutOpen(out handle,Resolve(device),ref format,IntPtr.Zero,UIntPtr.Zero,0));
        }

        async ValueTask ReleaseFirstAsync(CancellationToken token)
        {
            IntPtr header=pending.Peek();
            long deadline=Environment.TickCount64+5000;
            while ((Marshal.ReadInt32(header,FlagsOffset)&1)==0) // WHDR_DONE
            {
                token.ThrowIfCancellationRequested();
                if (Environment.TickCount64>=deadline) throw new IOException("스트리밍 재생 시간 초과");
                await Task.Delay(5,token).ConfigureAwait(false);
            }
            Require(waveOutUnprepareHeader(handle,header,(uint)HeaderSize));
            Marshal.FreeHGlobal(pending.Dequeue());
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> pcm,CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(handle==IntPtr.Zero,this);
            if (pcm.Length%2!=0) throw new InvalidDataException("PCM16 샘플 길이 오류");
            while (!pcm.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                if (pending.Count==Capacity) await ReleaseFirstAsync(token).ConfigureAwait(false);
                int length=Math.Min(pcm.Length,BlockSize);
                pcm.Span[..length].CopyTo(scratch);
                if (volume!=100) AdjustVolume(scratch.AsSpan(0,length),volume);
                IntPtr header=Marshal.AllocHGlobal(HeaderSize+length);
                try
                {
                    var data=header+HeaderSize;
                    Marshal.Copy(scratch,0,data,length);
                    Marshal.StructureToPtr(new Header { Data=data,Length=(uint)length },header,false);
                    Require(waveOutPrepareHeader(handle,header,(uint)HeaderSize));
                }
                catch { Marshal.FreeHGlobal(header); throw; }
                // Dispose must also unprepare this buffer if cancellation or write fails.
                pending.Enqueue(header);
                token.ThrowIfCancellationRequested();
                Require(waveOutWrite(handle,header,(uint)HeaderSize));
                pcm=pcm[length..];
            }
        }

        public async ValueTask DrainAsync(CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(handle==IntPtr.Zero,this);
            while (pending.Count>0) await ReleaseFirstAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }

        public void Dispose()
        {
            if (handle==IntPtr.Zero) return;
            uint error=pending.Count==0 ? 0 : waveOutReset(handle);
            while (pending.TryDequeue(out var header))
            {
                uint release=waveOutUnprepareHeader(handle,header,(uint)HeaderSize);
                // Never free a buffer that may still be owned by the driver.
                if (release==0) Marshal.FreeHGlobal(header);
                else if (error==0) error=release;
            }
            uint close=waveOutClose(handle);
            handle=IntPtr.Zero;
            Require(error!=0 ? error : close);
        }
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
