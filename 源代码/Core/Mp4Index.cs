using System.Buffers.Binary;
using System.Text;
using static FrameOrder.Ensure;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FrameOrder;

internal sealed partial class Mp4Index
{
    private readonly record struct Box(int Start, int End, string Type)
    {
        public int Length => End-Start;
    }
    private readonly FileStream source;
    private readonly long fileSize, moviePos, dataStart, dataEnd;
    private readonly int movieLength;
    private readonly Box[] chain;
    private readonly Box? edit;
    private readonly Dictionary<string,Box> tables = new();
    private readonly string codec;
    private readonly int width, height, movieScale, mediaScale;
    private byte[] window = [];
    private int windowStart;
    private readonly byte[]? movie;
    public long SampleCount { get; }

    // The fast path loads only the headers needed to determine eligibility.
    private ReadOnlySpan<byte> Bytes(int p, int n)
    {
        That(p >= 0 && n >= 0 && p <= movieLength - n);
        if (movie != null) return movie.AsSpan(p,n);
        if (p < windowStart || p+n > windowStart+window.Length)
        {
            windowStart = p;
            window = new byte[Math.Min(movieLength-p,Math.Max(n,8192))];
            MediaCopy.ReadAt(source,moviePos+p,window);
        }
        return window.AsSpan(p-windowStart,n);
    }
    private ReadOnlySpan<byte> Field(Box box, int offset, int n)
    {
        That(offset >= 0 && offset <= box.Length-n);
        return Bytes(box.Start + offset,n);
    }
    private int I32(Box box, int offset) => ReadInt32BigEndian(Field(box,offset,4));
    private uint U32(Box box, int offset) => ReadUInt32BigEndian(Field(box,offset,4));
    private int Int(Box box, int offset)
    {
        int value = I32(box,offset);
        That(value >= 0);
        return value;
    }
    private List<Box> Children(Box parent, int skip = 8)
    {
        That(skip >= 8 && parent.Length >= skip);
        List<Box> result = [];
        for (int pos = parent.Start + skip; pos < parent.End;)
        {
            That(parent.End - pos >= 8 && result.Count < 20_000);
            var head = Bytes(pos,8);
            int length = ReadInt32BigEndian(head);
            That(length >= 8 && length <= parent.End-pos);
            result.Add(new(pos,pos+length,Encoding.Latin1.GetString(head[4..])));
            pos += length;
        }
        return result;
    }
    private static Box? Find(List<Box> children, string type)
    {
        Box? match = null;
        foreach (var item in children)
        {
            if (item.Type != type) continue;
            That(match == null,"同一轨道包含重复索引");
            match = item;
        }
        return match;
    }
    private Box Child(Box parent, string type, int skip = 8) =>
        Find(Children(parent,skip),type) ?? throw new Unsupported($"缺少 {type} 索引");
    private Box Table(string key) => tables.TryGetValue(key,out var box) ? box :
        throw new Unsupported($"缺少 {key} 索引");
    private int Scale(Box box)
    {
        int version = Field(box,8,1)[0];
        That(version is 0 or 1);
        int scale = Int(box,version == 1 ? 28 : 20);
        That(scale > 0);
        return scale;
    }
    internal Mp4Index(FileStream input, bool skim)
    {
        source = input;
        fileSize = input.Length;
        Span<byte> header = stackalloc byte[16];
        int boxes = 0;
        for (long pos = 0; pos < fileSize;)
        {
            That(fileSize-pos >= 8 && ++boxes <= 100_000);
            MediaCopy.ReadAt(input,pos,header[..8]);
            long size = ReadUInt32BigEndian(header);
            string type = Encoding.Latin1.GetString(header[4..8]);
            bool large = size == 1;
            if (large)
            {
                That(fileSize-pos >= 16);
                MediaCopy.ReadAt(input,pos+8,header[8..]);
                size = ReadInt64BigEndian(header[8..]);
            }
            That(size >= (large ? 16 : 8) && size <= fileSize-pos,"MP4 索引或数据不完整");
            That(type is not ("moof" or "mfra" or "sidx"), "暂不支持重建分片 MP4");
            if (type == "moov")
            {
                That(movieLength == 0 && !large && size is > 8 and <= 201326592);
                moviePos = pos; movieLength = (int)size;
            }
            if (type == "mdat")
            {
                That(dataEnd == 0,"暂不支持多个媒体数据区");
                dataStart = pos + (large ? 16 : 8);
                dataEnd = pos + size;
            }
            pos += size;
        }
        That(movieLength > 0 && dataEnd > dataStart,"缺少 MP4 索引或媒体数据区");
        if (!skim)
        {
            movie = new byte[movieLength];
            MediaCopy.ReadAt(input,moviePos,movie);
        }
        var moov = new Box(0,movieLength,"moov");
        var children = Children(moov);
        var videos = children.Where(b => b.Type == "trak" &&
            Field(Child(Child(b,"mdia"),"hdlr"),16,4).SequenceEqual("vide"u8)).ToList();
        That(videos.Count == 1 && !children.Any(b => b.Type == "mvex"),"需要单视频轨的非分片 MP4");
        var track = videos[0];
        var media = Child(track,"mdia");
        var minf = Child(media,"minf");
        var stbl = Child(minf,"stbl");
        chain = [moov,track,media,minf,stbl];
        foreach (var table in Children(stbl))
        {
            if (table.Type is "stsd" or "stts" or "stsz" or "stco" or "co64" or "stsc" or "stss" or "ctts")
                That(tables.TryAdd(table.Type,table),"重复的 MP4 时间或位置索引");
        }
        var stsd = Table("stsd");
        var entries = Children(stsd,16);
        That(Int(stsd,12) == 1 && entries.Count == 1,"不支持多种视频采样格式");
        var entry = entries[0];
        codec = entry.Type;
        width = ReadUInt16BigEndian(Field(entry,32,2));
        height = ReadUInt16BigEndian(Field(entry,34,2));
        movieScale = Scale(Child(moov,"mvhd"));
        mediaScale = Scale(Child(media,"mdhd"));
        edit = Find(Children(track),"edts");
        if (tables.TryGetValue("stsz",out var sizes)) SampleCount = U32(sizes,16);
    }
    public VideoInfo Describe() => new(codec,width,height,
        tables.ContainsKey("ctts") ? "已有显示偏移表" :
        codec is not ("avc1" or "hvc1" or "hev1") ? "编码不支持修复" :
        edit == null ? "缺少编辑表" : null);

    private static void NeedBoundary(bool condition)
    {
        That(condition,"帧时长变化较大，无法确认是独立片段的边界");
    }
    private HashSet<int> SegmentStarts(Box stts, int count)
    {
        int runs = Int(stts,12);
        NeedBoundary(count >= 120 && runs <= 256 && tables.ContainsKey("stss"));
        int longest = 0, normal = 0;
        for (int i = 0; i < runs; i++)
        {
            int run = Int(stts,16+8*i);
            if (run > longest) { longest = run; normal = Int(stts,20+8*i); }
        }
        var stss = Table("stss");
        int keys = Int(stss,12);
        NeedBoundary(keys <= count && stss.Length == 16 + 4*keys);
        var sync = new bool[count];
        for (int i = 0; i < keys; i++)
        {
            int key = Int(stss,16+4*i)-1;
            NeedBoundary(key >= 0 && key < count);
            sync[key] = true;
        }
        HashSet<int> required = [];
        for (int i = 0, frame = 0; i < runs; i++)
        {
            int run = Int(stts,16+8*i), delta = Int(stts,20+8*i);
            if (delta != normal && frame != count-1)
            {
                NeedBoundary(run == 1);
                if (sync[frame] && delta >= normal/8d && delta <= normal*1.5) required.Add(frame);
                else if (sync[frame+1] && delta > normal && delta <= normal*8L) required.Add(frame+1);
                else NeedBoundary(false);
            }
            frame += run;
        }
        NeedBoundary(required.Count > 0 && required.Count <= (count+119)/120);
        return required;
    }
    // A short introduction can alternate between two adjacent timebase ticks.
    // Consider only complete stts runs within the first sixteen frames.
    private static bool UniformWithLead(List<int> lead, int min, int max)
    {
        if (lead.Count == 0) return max-min <= 1;
        while (lead.Count > 0 && max-min <= 1)
        {
            int low = lead.Min(), high = lead.Max();
            if (high-low <= 1 && low >= min*.8 && high <= max*1.25) return true;
            int last = lead[^1];
            lead.RemoveAt(lead.Count-1);
            min = Math.Min(min,last);
            max = Math.Max(max,last);
        }
        return false;
    }
    private (long[] Ticks, long Total, HashSet<int>? Starts) Ticks(int count)
    {
        var stts = Table("stts");
        int runs = Int(stts,12);
        That(runs > 0 && runs <= count && stts.Length == 16 + 8*runs);
        var ticks = new long[count];
        int n = 0, min = int.MaxValue, max = 0;
        List<int> lead = [];
        long time = 0;
        for (int i = 0; i < runs; i++)
        {
            int run = Int(stts,16+i*8), delta = Int(stts,20+i*8);
            That(run > 0 && run <= count-n && delta > 0);
            if (n+run <= 16 && count >= 120) lead.Add(delta);
            else if (n < count-1) { min = Math.Min(min,delta); max = Math.Max(max,delta); }
            for (int j = 0; j < run; j++) { ticks[n++] = time; time += delta; }
        }
        That(n == count && max > 0);
        bool uniform = UniformWithLead(lead,min,max);
        return (ticks,time,uniform ? null : SegmentStarts(stts,count));
    }
    private (int Offset, int Trim) Edit(long time)
    {
        var edits = Children(edit!.Value);
        That(edits.Count == 1 && edits[0].Type == "elst");
        var list = edits[0];
        int entries = Int(list,12), gap = entries == 2 ? 12 : 0;
        That(list.Length == gap+28 && (entries == 1 || (entries == 2 && I32(list,20) == -1)) &&
            Field(list,8,1)[0] == 0 && I32(list,gap+20) >= 0 && U32(list,gap+24) == 65536,
            "不支持多段或变速编辑表");
        double unit = (double)mediaScale/movieScale;
        double cut = time - U32(list,gap+16) * unit;
        int trim = Math.Abs(cut) <= unit ? 0 : Int(list,gap+20);
        That(Math.Abs(cut-trim) <= unit+1,"编辑表与视频时长不符");
        return (list.Start+gap+20,trim);
    }
}
