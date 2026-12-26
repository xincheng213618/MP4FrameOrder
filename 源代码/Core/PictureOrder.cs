using System.Buffers.Binary;

namespace FrameOrder;

// Restricted progressive streams only. The display slots for each IDR span
// must be a permutation. No B-frame pattern is guessed.
internal sealed class PictureOrder
{
    private static void Require(bool test, string message = "帧头不支持，无法安全重建")
    {
        if (!test) throw new Unsupported(message);
    }

    // NAL payload with emulation-prevention bytes, read on demand.
    private ref struct Bits(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> data = bytes;
        private int offset, left, current;
        public int Read(int n = 1)
        {
            int result = 0;
            while (n-- > 0)
            {
                if (left == 0)
                {
                    if (offset >= 2 && offset < data.Length && data[offset] == 3 &&
                        data[offset-1] == 0 && data[offset-2] == 0) offset++;
                    Require(offset < data.Length);
                    current = data[offset++];
                    left = 8;
                }
                result = (result << 1) | ((current >> --left) & 1);
            }
            return result;
        }
        public int Ue()
        {
            int zeros = 0;
            while (Read() == 0) Require(++zeros < 24);
            return (1 << zeros) - 1 + Read(zeros);
        }
    }

    private readonly record struct Layout(int SpsId, int Profile, int Luma, int Chroma, int FrameBits,
        int Length, int Width, int Height);
    private readonly record struct Header(bool Reset, int Lsb, bool Reference);
    private readonly bool avc;
    private readonly bool[] seen;
    private Layout? sequence;
    private int? ppsId;
    private int length, prefix, extra;
    private readonly Dictionary<int,byte[]> parameters = [];
    private int previousLsb, previousMsb, groupBase, maxDisplay = -1;

    internal PictureOrder(string codec, ReadOnlySpan<byte> config, int count)
    {
        avc = codec == "avc1";
        seen = new bool[count];
        if (avc) ReadAvc(config); else ReadHevc(config);
        Require(length is >= 4 and <= 16);
    }

    private static ReadOnlySpan<byte> Parameter(ReadOnlySpan<byte> config, ref int pos)
    {
        Require(pos + 2 <= config.Length);
        int size = BinaryPrimitives.ReadUInt16BigEndian(config[pos..]);
        pos += 2;
        Require(size >= 2 && pos + size <= config.Length);
        pos += size;
        return config.Slice(pos-size,size);
    }
    private void Sps(ReadOnlySpan<byte> nal)
    {
        Require((nal[0] & 0x9f) == 7);
        var b = new Bits(nal[1..]);
        int profile = b.Read(8);
        b.Read(16);
        int id = b.Ue();
        Require(id <= 31 && profile is 66 or 77 or 88 or 100 or 110);
        int luma = 0, chroma = 0;
        if (profile >= 100)
        {
            Require(b.Ue() == 1);
            luma = b.Ue(); chroma = b.Ue(); b.Read();
            Require(b.Read() == 0);
        }
        int frameBits = b.Ue() + 4;
        Require(b.Ue() == 0, "不支持此 H.264 显示序号类型");
        int pocLength = b.Ue() + 4;
        b.Ue(); b.Read();
        int width = b.Ue(), height = b.Ue();
        Require(frameBits <= 16 && pocLength <= 16 && b.Read() == 1, "不支持隔行视频或异常帧序位宽");
        // Differences in VUI, level and QP do not change these slice fields.
        var next = new Layout(id,profile,luma,chroma,frameBits,pocLength,width,height);
        sequence ??= next;
        Require(sequence == next, "SPS 帧序参数冲突，无法安全重建");
        length = pocLength;
    }
    private void Pps(ReadOnlySpan<byte> nal)
    {
        Require((nal[0] & 0x9f) == 8);
        var b = new Bits(nal[1..]);
        int id = b.Ue();
        ppsId ??= id;
        Require(id <= 255 && ppsId == id && b.Ue() == sequence!.Value.SpsId, "PPS 引用不一致，无法安全重建");
        b.Read();
        Require(b.Read() == 0 && b.Ue() == 0);
    }
    private void ReadAvc(ReadOnlySpan<byte> config)
    {
        Require(config.Length >= 7 && config[0] == 1);
        prefix = (config[4] & 3) + 1;
        int pos = 6, count = config[5] & 31;
        Require(count > 0);
        for (int i = 0; i < count; i++) Sps(Parameter(config,ref pos));
        Require(pos < config.Length);
        count = config[pos++];
        Require(count > 0);
        for (int i = 0; i < count; i++) Pps(Parameter(config,ref pos));
    }
    private Header? AvcSlice(ReadOnlySpan<byte> nal)
    {
        Require((nal[0] & 128) == 0);
        int type = nal[0] & 31;
        if (type is 6 or 9 or 12) return null;
        if (type == 7) { Sps(nal); return null; }
        if (type == 8) { Pps(nal); return null; }
        bool reference = (nal[0] & 96) != 0;
        Require(type == 1 || (type == 5 && reference));
        var bits = new Bits(nal[1..]);
        Require(bits.Ue() == 0);
        bits.Ue();
        Require(bits.Ue() == ppsId);
        bits.Read(sequence!.Value.FrameBits);
        if (type == 5) bits.Ue();
        return new(type == 5,bits.Read(length),reference);
    }

    private void ReadHevc(ReadOnlySpan<byte> config)
    {
        Require(config.Length >= 23 && config[0] == 1);
        prefix = (config[21] & 3) + 1;
        int pos = 23;
        for (int i = 0; i < config[22]; i++)
        {
            Require(pos + 3 <= config.Length);
            int type = config[pos++] & 63;
            int count = BinaryPrimitives.ReadUInt16BigEndian(config[pos..]);
            pos += 2;
            for (int j = 0; j < count; j++)
            {
                var nal = Parameter(config,ref pos);
                if (type is < 32 or > 34) continue;
                Require(nal.Length >= 3 && ((nal[0] >> 1) & 63) == type);
                Require(!parameters.TryGetValue(type,out var saved) || nal.SequenceEqual(saved));
                parameters[type] = nal.ToArray();
            }
        }
        Require(parameters.ContainsKey(33) && parameters.ContainsKey(34));
        var sps = new Bits(parameters[33].AsSpan(2));
        sps.Read(4);
        int layers = sps.Read(3);
        sps.Read(); sps.Read(96);
        Span<int> flags = stackalloc int[8];
        for (int i = 0; i < layers; i++) flags[i] = sps.Read(2);
        if (layers > 0) sps.Read(2 * (8-layers));
        for (int i = 0; i < layers; i++)
        {
            if ((flags[i] & 2) != 0) sps.Read(88);
            if ((flags[i] & 1) != 0) sps.Read(8);
        }
        int id = sps.Ue();
        Require(sps.Ue() == 1);
        sps.Ue(); sps.Ue();
        if (sps.Read() == 1) { sps.Ue(); sps.Ue(); sps.Ue(); sps.Ue(); }
        sps.Ue(); sps.Ue();
        length = sps.Ue() + 4;
        var pps = new Bits(parameters[34].AsSpan(2));
        ppsId = pps.Ue();
        Require(pps.Ue() == id);
        pps.Read();
        Require(pps.Read() == 0);
        extra = pps.Read(3);
    }
    private Header? HevcSlice(ReadOnlySpan<byte> nal)
    {
        Require(nal.Length >= 2 && (nal[0] & 128) == 0);
        int type = (nal[0] >> 1) & 63;
        if (type is 35 or 38 or 39 or 40) return null;
        if (type is >= 32 and <= 34)
        {
            Require(parameters.TryGetValue(type,out var saved) && nal.SequenceEqual(saved),
                "HEVC 帧内参数与索引不符，无法安全重建");
            return null;
        }
        Require((type <= 9 || type is 19 or 20 or 21) && (nal[0] & 1) == 0 &&
            (nal[1] & 248) == 0 && (nal[1] & 7) != 0);
        var bits = new Bits(nal[2..]);
        Require(bits.Read() == 1);
        if (type >= 16) bits.Read();
        Require(bits.Ue() == ppsId);
        bits.Read(extra); bits.Ue();
        bool reset = type is 19 or 20;
        bool reference = (nal[1] & 7) == 1 && type is not (0 or 2 or 4 or 6 or 7 or 8 or 9);
        return new(reset, reset ? 0 : bits.Read(length), reference);
    }

    public int Display(int index, long position, int size, MediaCopy source, bool needReset)
    {
        long end = position + size;
        Header? header = null;
        while (header == null && position + prefix < end)
        {
            var bytes = source.Range(position,(int)Math.Min(prefix+64,end-position));
            long n = 0;
            for (int i = 0; i < prefix; i++) n = (n << 8) | bytes[i];
            position += prefix;
            if (n <= 0 || n > end-position)
                throw new Unsupported($"第 {index+1:N0} 帧的 NAL 长度与 MP4 索引不符，无法安全重建",
                    zeroFirstNal:n == 0 && position-prefix == end-size);
            var payload = bytes.Slice(prefix,(int)Math.Min(n,64));
            int type = (payload[0] >> 1) & 63;
            if (!avc && type is >= 32 and <= 34 && n > payload.Length)
            {
                Require(n <= ushort.MaxValue);
                payload = source.Range(position,(int)n);
            }
            header = avc ? AvcSlice(payload) : HevcSlice(payload);
            position += n;
        }
        Require(header.HasValue);
        var frame = header.GetValueOrDefault();
        if (needReset || index == 0) Require(frame.Reset,"帧时长变化处没有独立的 IDR 起点");
        int lsb = frame.Lsb, msb = previousMsb, modulus = 1 << length;
        if (frame.Reset)
        {
            Require(lsb == 0 && maxDisplay == index-1, "跨关键帧的显示序号不连续");
            groupBase = index;
            msb = 0;
        }
        else if (previousLsb-lsb >= modulus/2) msb += modulus;
        else if (lsb-previousLsb > modulus/2) msb -= modulus;
        if (frame.Reference) { previousLsb = lsb; previousMsb = msb; }
        int step = avc ? 2 : 1;
        int display = groupBase + (msb + lsb) / step;
        if ((msb+lsb) % step != 0 || display < groupBase || display >= seen.Length ||
            seen[display] || Math.Abs(display-index) > 16)
            throw new Unsupported($"第 {index+1:N0} 帧的显示序号重复、越界或不连续");
        seen[display] = true;
        maxDisplay = Math.Max(maxDisplay,display);
        return display;
    }
}
