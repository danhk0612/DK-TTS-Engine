static class StorageTests
{
    const int DiskFull=unchecked((int)0x80070070);

    // Write a real partial file, then simulate Windows ERROR_DISK_FULL.
    sealed class LimitedFile(string path,int limit=96) : FileStream(path,FileMode.CreateNew)
    {
        public override void Write(byte[] buffer,int offset,int count) =>
            Write(buffer.AsSpan(offset,count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            int remaining=(int)Math.Max(0,limit-Position);
            int count=Math.Min(remaining,buffer.Length);
            if (count>0)
            {
                byte[] part=buffer[..count].ToArray();
                base.Write(part,0,count);
            }
            if (count<buffer.Length) throw new IOException("simulated disk full",DiskFull);
        }
    }

    public static void Run()
    {
        var dir=Directory.CreateTempSubdirectory("dk-write-");
        try
        {
            var audio=new Audio(22050,Enumerable.Repeat((byte)1,4096).ToArray());
            string path=Path.Combine(dir.FullName,"original.wav");
            var old=new Audio(22050,[1,0]).ToWave();
            File.WriteAllBytes(path,old);
            bool fail=true;
            int limit=96, calls=0, opens=0;
            var cache=new Cache(Path.Combine(dir.FullName,"cache"),"limited",_=>{ calls++; return audio; },
                openTemp:temp=>{
                    opens++;
                    return fail ? new LimitedFile(temp,limit) : new FileStream(temp,FileMode.CreateNew);
                });
            var request=new Request("저장 시험");
            foreach (bool enabled in new[]{true,false})
            {
                try { cache.Render(request,path,enabled:enabled); throw new Exception("디스크 부족 누락"); }
                catch (IOException ex) when (ex.HResult==DiskFull) { }
                if (!File.ReadAllBytes(path).SequenceEqual(old) || File.Exists(cache.PathFor(request)) ||
                    dir.EnumerateFiles("*.tmp",SearchOption.AllDirectories).Any())
                    throw new Exception("실패 후 파일 보존 오류");
            }
            var expected=audio.ToWave();
            // Fail halfway through writing the trailing checksum.
            limit=expected.Length-16;
            try { cache.RenderWave(request); throw new Exception("체크섬 쓰기 실패 누락"); }
            catch (IOException ex) when (ex.HResult==DiskFull) { }
            if (File.Exists(cache.PathFor(request)) || dir.EnumerateFiles("*.tmp",SearchOption.AllDirectories).Any())
                throw new Exception("실패한 체크섬 파일 잔류");
            int before=opens;
            if (!cache.RenderWave(request,enabled:false).SequenceEqual(expected) || opens!=before)
                throw new Exception("캐시 우회 중 쓰기 발생");
            fail=false;
            if (!cache.RenderWave(request).SequenceEqual(expected)) throw new Exception("저장 재시도 오류");
            fail=true;
            before=opens;
            int generated=calls;
            if (!cache.RenderWave(request).SequenceEqual(expected) || opens!=before)
                throw new Exception("캐시 적중 중 새 WAV 쓰기 발생");
            try { cache.Render(request,path); throw new Exception("출력 사본 쓰기 실패 누락"); }
            catch (IOException ex) when (ex.HResult==DiskFull) { }
            if (!File.ReadAllBytes(path).SequenceEqual(old) ||
                !File.ReadAllBytes(cache.PathFor(request)).SequenceEqual(expected) ||
                dir.EnumerateFiles("*.tmp",SearchOption.AllDirectories).Any())
                throw new Exception("출력 실패 후 원본 또는 캐시 손상");
            fail=false;
            if (!File.ReadAllBytes(cache.Render(request,path)).SequenceEqual(expected) || calls!=generated)
                throw new Exception("출력 재시도 중 재합성 또는 데이터 손상");
            Console.WriteLine("PASS simulated disk full checksum and copy, memory bypass, retry without synthesis");
            Console.WriteLine("PASS simulated disk full after partial write, cached/uncached original preserved, cleanup and retry");
        }
        finally { dir.Delete(true); }
    }
}
