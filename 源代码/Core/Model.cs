using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("FrameOrder.Tests")]

namespace FrameOrder;

public enum ScanMode { Sample, Quick, Full }
public enum Outcome { Pending, Good, Fixable, Review, Skipped, Failed, Retry, Fixed, Missing }
public enum SaveMode { Copy, Replace }
public record FileStamp(uint Volume, ulong Index, long Size, long Modified, long Created);
public record VideoInfo(string Codec, int Width, int Height, string? Restriction = null);
public record FrameStats(long Frames, long BFrames, long Backwards, long AfterB, long Equal, long Missing,
    double MaxMs, string First, string Starts, string Warning, double Duration, long Samples)
{
    [JsonIgnore] public bool Clean => Backwards == 0 && !Questionable;
    [JsonIgnore] public bool Questionable => Equal != 0 || Missing != 0 || Warning.Length != 0;
}
public record Verification(long Pictures, long Reordered, string Hash, FrameStats Check);
public record Result(string File, Outcome State = Outcome.Pending, string Note = "", FileStamp? Stamp = null,
    ScanMode Mode = ScanMode.Sample, VideoInfo? Video = null, FrameStats? Stats = null,
    string? Output = null, Verification? Verification = null)
{
    [JsonIgnore] public bool CanRepair => State is Outcome.Fixable or Outcome.Retry;
    [JsonIgnore] public bool CanBulkRemove => State is Outcome.Fixed or Outcome.Missing;
    [JsonIgnore] public bool InCheckQueue => State is not (Outcome.Missing or Outcome.Fixed) &&
        (State != Outcome.Skipped || (Stamp != null && Stats == null));
    [JsonIgnore] public bool HasIssue => State is Outcome.Review or Outcome.Failed or Outcome.Retry ||
        (State == Outcome.Skipped && Stats?.Backwards > 0);
    [JsonIgnore] public string Label => State switch {
        Outcome.Good => Mode == ScanMode.Full ? "全片正常" : "抽检正常",
        Outcome.Fixable => "PTS 回退",
        Outcome.Review => "需复核",
        Outcome.Skipped => "已跳过",
        Outcome.Failed => "检查失败",
        Outcome.Retry => "修复失败",
        Outcome.Fixed => "已修复",
        Outcome.Missing => "源文件缺失",
        _ => "待检查"
    };
}
public readonly record struct Step(string Stage, long Done = 0, long Total = 0, string Unit = "")
{
    public double Fraction => Total > 0 ? Math.Clamp((double)Done / Total,0,1) : 0;
}
public sealed class Interrupt : IDisposable
{
    private readonly CancellationTokenSource source = new();
    private readonly ManualResetEventSlim gate = new(true);
    public CancellationToken Token => source.Token;
    public bool Paused => !gate.IsSet;
    public void Pause() => gate.Reset();
    public void Resume() => gate.Set();
    public void Cancel() { source.Cancel(); gate.Set(); }
    public void Check()
    {
        Token.ThrowIfCancellationRequested();
        if (!gate.IsSet) gate.Wait(Token);
    }
    public void Dispose() { gate.Dispose(); source.Dispose(); }
}
internal sealed class Unsupported(string message, bool zeroFirstNal = false) : Exception(message)
{
    public bool ZeroFirstNal { get; } = zeroFirstNal;
}
internal static class Ensure
{
    public static void That(bool condition, string text = "MP4 索引不完整或超出支持范围")
    {
        if (!condition) throw new Unsupported(text);
    }
}

public static class Reports
{
    public static string Caption(this ScanMode mode) => mode switch {
        ScanMode.Quick => "快速筛查", ScanMode.Full => "全片检查", _ => "三段抽检"
    };
    public static string Size(long bytes) => bytes switch {
        >= 1_000_000_000 => $"{bytes/1e9:N2} GB",
        >= 1_000_000 => $"{bytes/1e6:N1} MB",
        >= 1000 => $"{bytes/1e3:N1} KB",
        _ => $"{bytes} B"
    };
    public static string Error(Exception e)
    {
        string value = e switch {
            FileNotFoundException => "找不到文件，请检查路径或磁盘连接",
            DirectoryNotFoundException => "找不到文件夹，请检查路径或磁盘连接",
            UnauthorizedAccessException => "没有读写权限，或文件为只读",
            PathTooLongException => "路径过长，请缩短文件名或目录层级",
            IOException io when (io.HResult & 0xffff) is 32 or 33 => "文件被其他程序占用，关闭后重试",
            IOException io when (io.HResult & 0xffff) is 112 or 39 => "磁盘可用空间不足",
            _ => e.Message
        };
        value = value.Replace('\r',' ').Replace('\n',' ').Trim();
        return value.Length > 700 ? value[..700] + "…" : value;
    }
    public static void WriteCsv(Stream stream, IEnumerable<Result> rows)
    {
        using var output = new StreamWriter(stream,new UTF8Encoding(true), leaveOpen:true);
        static string Cell(object? v)
        {
            string s = Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
            if (s.TrimStart() is [var c, ..] && "=+-@".Contains(c)) s = "'" + s;
            return "\"" + s.Replace("\"","\"\"") + "\"";
        }
        void Row(params object?[] values) => output.WriteLine(string.Join(",",values.Select(Cell)));
        Row("结果","路径","字节","检查方式","编码","宽度","高度","时长秒","各段首帧秒数","检查帧数","B帧数","PTS回退次数",
            "其中紧接B帧回退","最大回退毫秒","首次回退","相邻PTS相同","缺少PTS","备注","解码提示","输出路径",
            "重建总帧数","重排帧数","修复后检查帧数","修复后回退次数","复制区SHA-256");
        foreach (var r in rows)
        {
            var s = r.Stats;
            var v = r.Verification;
            Row(r.Label,r.File,r.Stamp?.Size,r.State == Outcome.Pending ? "" : r.Mode.Caption(),
                r.Video?.Codec,r.Video?.Width,r.Video?.Height,s?.Duration,s?.Starts,s?.Frames,s?.BFrames,
                s?.Backwards,s?.AfterB,s?.MaxMs,s?.First,s?.Equal,s?.Missing,r.Note,s?.Warning,r.Output,
                v?.Pictures,v?.Reordered,v?.Check.Frames,v?.Check.Backwards,v?.Hash);
        }
    }
}
