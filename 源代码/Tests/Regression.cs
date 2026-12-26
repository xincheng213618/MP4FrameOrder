using FrameOrder;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using static System.Buffers.Binary.BinaryPrimitives;

// Synthetic video only. No changes outside the temporary test folder.
internal static class Regression
{
    private static string RunProcess(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(30000)) { process.Kill(true); throw new TimeoutException(); }
        if (process.ExitCode != 0) throw new Exception("fixture command failed");
        return output.GetAwaiter().GetResult();
    }

    public static void Run(string root,string probe,Action<bool,string> test)
    {
        string file = Path.Combine(root,"join.mp4"), output = Path.Combine(root,"rebuild.test");
        RunProcess("ffmpeg","-v","error","-nostdin","-n","-f","lavfi","-i","testsrc2=size=320x180:rate=30:duration=12",
            "-c:v","libx264","-crf","16","-threads","1","-profile:v","main","-g","120","-bf","3","-video_track_timescale","30000",
            "-x264-params","b-adapt=0:b-pyramid=none:scenecut=0",file);
        byte[] data = File.ReadAllBytes(file);
        int Find(string type,int start = 0)
        {
            int p = data.AsSpan(start).IndexOf(Encoding.ASCII.GetBytes(type));
            if (p < 0) throw new InvalidDataException(type);
            return start+p;
        }
        int Get(int at) => ReadInt32BigEndian(data.AsSpan(at));
        void Set(int at,int value) => WriteInt32BigEndian(data.AsSpan(at),value);
        int mdat = Find("mdat")-4, end = mdat+Get(mdat);
        "free"u8.CopyTo(data.AsSpan(Find("ctts",end)));
        if (Get(Find("stco",end)+8) != 1) throw new InvalidDataException("one video chunk expected");
        int pos = Get(Find("stco",end)+12), stsz = Find("stsz",end);
        int count = Get(stsz+12);
        for (int f = 0; f < 48; f++) pos += Get(stsz+16+4*f);
        var original = data.ToArray();
        int Rebuild(Action<FileStream,Step>? action = null, Interrupt? interrupt = null)
        {
            File.WriteAllBytes(file,data);
            using var control = new Interrupt();
            using var source = File.OpenRead(file);
            using var dest = File.Open(output,FileMode.Create,FileAccess.ReadWrite,FileShare.None);
            var result = new Mp4Index(source,false).Rebuild(dest,interrupt ?? control,s=>action?.Invoke(dest,s));
            result.Proof.Verify(dest,false,interrupt ?? control,s=>action?.Invoke(dest,s));
            result.Proof.Verify(source,true,interrupt ?? control,_=>{});
            return result.Count;
        }
        void Reject(string expected, string name)
        {
            try { Rebuild(); throw new Exception("unexpected success: " + name); }
            catch (Unsupported e)
            {
                test(e.Message.Contains(expected) && data.SequenceEqual(File.ReadAllBytes(file)), name + " · " + e.Message);
            }
        }
        data.AsSpan(pos,end-pos).Clear();
        Reject("字节全零","confirmed zero tail");
        using (var c = new Interrupt())
        {
            try
            {
                Rebuild((_,s)=>{if (s.Stage=="核对媒体尾段") c.Cancel();},c);
                throw new Exception("cancel ignored");
            }
            catch (OperationCanceledException) { test(c.Token.IsCancellationRequested,"cancel zero-tail re-read"); }
        }
        data[end-1] = 1;
        Reject("NAL 长度","one nonzero byte prevents the diagnosis");
        data = original.ToArray();
        data.AsSpan(pos,4).Clear();
        Reject("NAL 长度","isolated corrupt NAL");
        data = original.ToArray();
        try
        {
            Rebuild((stream,stage)=>{
                if (stage.Stage == "校验媒体数据" && stage.Done == 0)
                    RandomAccess.Write(stream.SafeFileHandle,[(byte)(original[mdat+25]^1)],mdat+25);
            });
            throw new Exception("corrupted copy accepted");
        }
        catch (CopyMismatch ex)
        {
            test(ex.Message.Contains("SHA-256") && File.ReadAllBytes(file).SequenceEqual(original),
                "detect one-bit media error in a temporary copy");
        }
        try
        {
            Rebuild((stream,stage)=>{
                if (stage.Stage == "校验媒体数据" && stage.Done == 0)
                    RandomAccess.Write(stream.SafeFileHandle,[0],end+4);
            });
            throw new Exception("corrupted index accepted");
        }
        catch (CopyMismatch ex) { test(ex.Message.Contains("索引"),"verify new index independently"); }

        using (var control = new Interrupt())
        using (var first = File.OpenRead(file))
        using (var copy = File.Open(output,FileMode.Create,FileAccess.ReadWrite,FileShare.None))
        {
            var proof = new Mp4Index(first,false).Rebuild(copy,control,_=>{}).Proof;
            string other = Path.Combine(root,"second-read.test");
            foreach (int position in new[]{mdat+24,end+16})
            {
                var changed = original.ToArray();
                changed[position] ^= 1;
                File.WriteAllBytes(other,changed);
                using var second = File.OpenRead(other);
                try
                {
                    proof.Verify(second,true,control,_=>{});
                    throw new Exception("changed source passed verification");
                }
                catch (UnstableSource)
                {
                    test(true,position < end ? "source payload mismatch on reopen" : "source index mismatch on reopen");
                }
            }
        }
        var box = new byte[]{0,0,0,8,109,111,111,118};
        var split = box.ToArray();
        MediaCopy.MarkFree(split.AsSpan(0,6),0,0,box);
        MediaCopy.MarkFree(split.AsSpan(6),6,0,box);
        test(split.AsSpan(4).SequenceEqual("free"u8),"front moov type crosses a copy block");

        void Insert(int at, byte[] extra, params string[] names)
        {
            foreach (var name in new[]{"moov","trak","mdia","minf","stbl"}.Concat(names))
            {
                int box = Find(name,end)-4;
                Set(box,Get(box)+extra.Length);
            }
            data = [..data.AsSpan(0,at), ..extra, ..data.AsSpan(at)];
        }
        int config = Find("avcC",end)+4, sps = config+6;
        int size = 2+ReadUInt16BigEndian(data.AsSpan(sps));
        var duplicate = data.AsSpan(sps,size).ToArray();
        duplicate[5]++; // level only
        data[config+5]++;
        Insert(sps,duplicate,"stsd","avc1","avcC");
        int pps = sps+2*size+1;
        var picture = data.AsSpan(pps,2+ReadUInt16BigEndian(data.AsSpan(pps))).ToArray();
        picture[3] ^= 32;
        data[pps-1]++;
        Insert(pps,picture,"stsd","avc1","avcC");
        int stts = Find("stts",end), edit = Find("elst",end);
        if (Get(stts+8) != 1) throw new InvalidDataException("one run expected");
        Insert(stts+20,new byte[32],"stts");
        int stss = Find("stss",end);
        void Join(int boundary)
        {
            int[] timing = [1,500,boundary-2,1000,1,3000,1,500,359-boundary,1000];
            Set(stts+8,5);
            for (int i=0;i<timing.Length;i++) Set(stts+12+i*4,timing[i]);
            Set(edit+12,12033);
            Set(edit+16,0);
        }
        Join(120);
        test(Rebuild()==count && data.AsSpan(0,end).SequenceEqual(File.ReadAllBytes(output).AsSpan(0,end)),
            "multiple compatible AVC parameters plus IDR segment join preserve payload");
        string json = RunProcess(probe,"-v","error","-select_streams","V:0","-show_entries","frame=pts","-of","json",output);
        using var doc = JsonDocument.Parse(json);
        var frames = doc.RootElement.GetProperty("frames");
        test(frames.GetArrayLength()==360 && Enumerable.Range(0,360).All(i =>
            frames[i].GetProperty("pts").GetInt32()==i*1000-(i>0?500:0)+(i>=120?2000:0)-(i>120?500:0)),
            "all 360 original display ticks");
        Join(100);
        Reject("帧时长","reject unaligned variable timing");
        Set(stss+16,101);
        Reject("IDR","reject falsely marked keyframe");
        Set(stss+16,121);
        Join(120);
        data[pps+3] ^= 16;
        Reject("帧头","reject conflicting PPS");
        data[pps+3] ^= 16;
        data[sps+6] = 0;
        Reject("帧头","reject damaged first SPS even with valid duplicate");

        // A 25 fps lead and a 29.97 fps body use two adjacent tick lengths each.
        foreach (int intro in new[]{6,16,17})
        {
            data = original.ToArray();
            int table = Find("stts",end), editList = Find("elst",end);
            int[] lengths = Enumerable.Range(0,count).Select(i=>i<intro ? 1200-i%2 : 1000+i%2).ToArray();
            Insert(table+20,new byte[(count-1)*8],"stts");
            Set(table+8,count);
            for (int i=0;i<count;i++) { Set(table+12+i*8,1); Set(table+16+i*8,lengths[i]); }
            Set(editList+12,(int)Math.Round(lengths.Sum()/30d));
            Set(editList+16,0);
            if (intro==17) { Reject("帧时长","17-frame lead stays unsupported"); continue; }
            Rebuild();
            var ticks = RunProcess(probe,"-v","error","-select_streams","V:0","-show_entries","frame=pts","-of","json",output);
            using var timeline = JsonDocument.Parse(ticks);
            var decoded = timeline.RootElement.GetProperty("frames");
            int time = 0;
            bool match = decoded.GetArrayLength()==count;
            for (int i=0; i<count && match; i++)
            {
                match = decoded[i].GetProperty("pts").GetInt32()==time;
                time+=lengths[i];
            }
            test(match,$"{intro}-frame fractional lead preserves all {count} timestamps");
        }
    }
}
