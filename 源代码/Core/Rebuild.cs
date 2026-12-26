using static FrameOrder.Ensure;
using static System.Buffers.Binary.BinaryPrimitives;
namespace FrameOrder;

internal sealed partial class Mp4Index
{
    // Retain every sample time. Only add a ctts box and correct media_time.
    // The non-negative offset shift is cancelled exactly once by the edit.
    private byte[] UpdatedMovie(int[] offsets, int shift, int editOffset, int trim)
    {
        int insert = chain[^1].End;
        int entries = 1;
        for (int i = 1; i < offsets.Length; i++)
            if (offsets[i] != offsets[i-1]) entries++;
        int length = 16+8*entries;
        That(movieLength+length <= 192*1024*1024,"重建后的索引过大");
        var updated = new byte[movieLength+length];
        movie!.AsSpan(0,insert).CopyTo(updated);
        movie.AsSpan(insert).CopyTo(updated.AsSpan(insert+length));
        foreach (var box in chain)
            WriteInt32BigEndian(updated.AsSpan(box.Start),box.Length+length);
        // edts can occur before or after the media box.
        WriteInt32BigEndian(updated.AsSpan(editOffset >= insert ? editOffset+length : editOffset),checked(trim+shift));
        var table = updated.AsSpan(insert,length);
        WriteInt32BigEndian(table,length);
        "ctts"u8.CopyTo(table[4..]);
        WriteInt32BigEndian(table[12..],entries);
        for (int i = 0, p = 16; i < offsets.Length; p += 8)
        {
            int first = i++;
            while (i < offsets.Length && offsets[first] == offsets[i]) i++;
            WriteInt32BigEndian(table[p..],i-first);
            WriteInt32BigEndian(table[(p+4)..],checked(offsets[first]+shift));
        }
        return updated;
    }

    // Re-read the whole suffix directly. One damaged length does not prove
    // that any payload is missing. Never write a shortened timing table.
    private bool IsZeroTail(long start, Interrupt stop, Action<Step> report)
    {
        byte[] buffer = new byte[512 * 1024];
        for (long p = start; p < dataEnd; p += buffer.Length)
        {
            report(new("核对媒体尾段",p-start,dataEnd-start,"字节"));
            stop.Check();
            var block = buffer.AsSpan(0,(int)Math.Min(buffer.Length,dataEnd-p));
            MediaCopy.ReadAt(source,p,block);
            if (block.ContainsAnyExcept((byte)0)) return false;
        }
        return true;
    }

    public (int Count, int Moved, CopyProof Proof) Rebuild(FileStream dest, Interrupt stop, Action<Step> report)
    {
        That(movie != null && dest.Length == 0);
        if (Describe().Restriction is { } reason) throw new Unsupported(reason);
        var stsz = Table("stsz");
        int count = Int(stsz,16);
        That(count is >= 2 and <= 4_000_000 && Int(stsz,12) == 0 && stsz.Length == 20 + 4*count);
        var entry = Children(Table("stsd"),16).Single();
        var config = Child(entry,codec == "avc1" ? "avcC" : "hvcC",86);
        var order = new PictureOrder(codec,Field(config,8,config.Length-8),count);
        var (ticks,total,starts) = Ticks(count);
        var (editOffset,trim) = Edit(total);
        var stsc = Table("stsc");
        bool large = tables.ContainsKey("co64");
        That(large != tables.ContainsKey("stco"));
        var chunks = Table(large ? "co64" : "stco");
        int chunkCount = Int(chunks,12), runs = Int(stsc,12);
        That(runs > 0 && runs <= chunkCount && chunkCount <= count && Int(stsc,16) == 1 &&
             chunks.Length == 16 + (large ? 8 : 4)*chunkCount && stsc.Length == 16 + 12*runs);
        long copyEnd = moviePos+movieLength == fileSize ? moviePos : fileSize;
        That(copyEnd >= dataEnd);
        using var copy = new MediaCopy(source,dest,copyEnd,moviePos,movie!,stop,report);
        var offsets = new int[count];
        int frame = 0, run = 0, shift = 0, moved = 0;
        long previous = dataStart;
        (int Frame, long Start, Unsupported Error)? suspect = null;
        for (int i = 1; i <= chunkCount; i++)
        {
            if (run+1 < runs && Int(stsc,16+12*(run+1)) == i) run++;
            int samples = Int(stsc,20+12*run);
            That(samples > 0 && samples <= count-frame && Int(stsc,24+12*run) == 1);
            long pos = large ? ReadInt64BigEndian(Field(chunks,16+8*(i-1),8)) : U32(chunks,16+4*(i-1));
            That(pos >= previous && pos < dataEnd);
            for (int j = 0; j < samples; j++, frame++)
            {
                if ((frame & 1023) == 0) stop.Check();
                int size = Int(stsz,20+4*frame);
                That(size > 0 && size <= dataEnd-pos);
                long start = pos;
                pos += size;
                if (suspect != null) continue;
                int display;
                try { display = order.Display(frame,start,size,copy,starts?.Contains(frame) == true); }
                catch (Unsupported e) when (e.ZeroFirstNal && count-frame >= 3 &&
                    dataEnd-start is >= 65536 and <= 16777216)
                {
                    suspect = (frame,start,e);
                    continue;
                }
                long delta = ticks[display]-ticks[frame];
                That(Math.Abs(delta) < 0x40000000);
                if (delta != 0) moved++;
                offsets[frame] = (int)delta;
                shift = Math.Max(shift,-(int)delta);
            }
            previous = pos;
        }
        if (suspect is { } tail)
        {
            if (frame != count || run+1 != runs || !IsZeroTail(tail.Start,stop,report)) throw tail.Error;
            throw new Unsupported($"第 {tail.Frame+1:N0} 帧起至媒体区末尾 {dataEnd-tail.Start:N0} 字节全零，原始媒体数据缺失，请补源");
        }
        That(frame == count && run+1 == runs && shift > 0,"未证实存在需要重排的帧");
        byte[] updated = UpdatedMovie(offsets,shift,editOffset,trim);
        return (count,moved,copy.Finish(updated));
    }
}
