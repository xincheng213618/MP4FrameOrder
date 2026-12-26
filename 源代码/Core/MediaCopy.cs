using System.Security.Cryptography;
using static FrameOrder.Ensure;

namespace FrameOrder;

internal sealed class CopyMismatch(string message) : IOException(message);
internal sealed class UnstableSource() : IOException("两次读取原片的内容不一致，已停止替换。请检查磁盘或网络后重新检查");

// The NAL reader and copier share a bounded sequential buffer. No full
// movie is held in memory, and only a private, newly created file is written.
internal sealed class MediaCopy(FileStream input, FileStream output, long limit, long moviePos, byte[] original,
    Interrupt stop, Action<Step> report) : IDisposable
{
    internal const int BlockSize = 4 * 1024 * 1024;
    private readonly byte[] buffer = new byte[BlockSize];
    private long position;
    private int valid;
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public static void ReadAt(FileStream file, long pos, Span<byte> dest)
    {
        while (!dest.IsEmpty)
        {
            int n = RandomAccess.Read(file.SafeFileHandle,dest,pos);
            if (n <= 0) throw new EndOfStreamException("文件读取不完整");
            pos += n;
            dest = dest[n..];
        }
    }
    private void Advance()
    {
        stop.Check();
        That(position < limit);
        report(new("重建帧序",position,limit,"字节"));
        valid = (int)Math.Min(BlockSize,limit-position);
        var span = buffer.AsSpan(0,valid);
        ReadAt(input,position,span);
        MarkFree(span,position,moviePos,original);
        hash.AppendData(span);
        RandomAccess.Write(output.SafeFileHandle,span,position);
        position += valid;
    }
    // When moving a front moov, leave a free box of the same length.
    // Account for a four-character code straddling two copy blocks.
    internal static void MarkFree(Span<byte> span, long position, long offset, byte[] index)
    {
        long a = Math.Max(position,offset), b = Math.Min(position+span.Length,offset+index.Length);
        if (b <= a) return;
        if (!span.Slice((int)(a-position),(int)(b-a)).SequenceEqual(index.AsSpan((int)(a-offset),(int)(b-a))))
            throw new UnstableSource();
        long type = offset+4;
        long start = Math.Max(position,type), end = Math.Min(position+span.Length,type+4);
        if (end > start)
            "free"u8.Slice((int)(start-type),(int)(end-start)).CopyTo(span[(int)(start-position)..]);
    }
    internal ReadOnlySpan<byte> Range(long offset, int length)
    {
        That(offset >= 0 && length > 0 && offset <= limit-length);
        while (position <= offset) Advance();
        long local = offset - (position-valid);
        if (local >= 0 && local + length <= valid) return buffer.AsSpan((int)local,length);
        var temp = new byte[length];
        ReadAt(input,offset,temp);
        return temp;
    }
    public CopyProof Finish(byte[] movie)
    {
        while (position < limit) Advance();
        stop.Check();
        report(new("写入显示偏移表"));
        RandomAccess.Write(output.SafeFileHandle,movie,limit);
        output.Flush(true);
        return new(limit,moviePos,hash.GetHashAndReset(),movie,original);
    }
    public void Dispose() => hash.Dispose();
}

// Run after closing the writer. Reopen by name under a read lock, verify
// identity and read from that new handle. The source and copy must each
// match the bytes used to calculate the frame order on the first pass.
internal sealed class CopyProof(long limit, long moviePos, byte[] expected, byte[] movie, byte[] original)
{
    public string Hash => Convert.ToHexString(expected);
    public void Verify(FileStream file, bool source, Interrupt stop, Action<Step> report)
    {
        long size = source ? Math.Max(limit,moviePos+original.Length) : limit+movie.Length;
        if (RandomAccess.GetLength(file.SafeFileHandle) != size)
            throw source ? new UnstableSource() : new CopyMismatch("副本校验失败，文件长度不一致");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[MediaCopy.BlockSize];
        for (long i = 0; i < limit; i += buffer.Length)
        {
            report(new(source ? "独立复读原片" : "校验媒体数据",i,limit,"字节"));
            stop.Check();
            var block = buffer.AsSpan(0,(int)Math.Min(buffer.Length,limit-i));
            MediaCopy.ReadAt(file,i,block);
            if (source) MediaCopy.MarkFree(block,i,moviePos,original);
            hash.AppendData(block);
        }
        if (!hash.GetHashAndReset().AsSpan().SequenceEqual(expected))
            throw source ? new UnstableSource() : new CopyMismatch("副本校验失败，媒体数据 SHA-256 不一致");
        if (source && moviePos < limit) return;
        var index = source ? original : movie;
        for (int i = 0; i < index.Length; i += buffer.Length)
        {
            stop.Check();
            var block = buffer.AsSpan(0,Math.Min(buffer.Length,index.Length-i));
            MediaCopy.ReadAt(file,(source ? moviePos : limit)+i,block);
            if (!block.SequenceEqual(index.AsSpan(i,block.Length)))
                throw source ? new UnstableSource() : new CopyMismatch("副本校验失败，索引不一致");
        }
    }
}
