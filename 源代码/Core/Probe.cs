using System.Diagnostics;
using System.Globalization;
using System.Text;
using static System.Globalization.CultureInfo;

namespace FrameOrder;

internal sealed class Probe(string executable)
{
    private sealed class Part
    {
        public long Frames, BFrames, Backwards, AfterB, Equal, Missing, Count;
        public double MaxMs, Origin, Duration;
        public double? Start;
        public string Error = "", First = "", Codec = "";
        public int Width, Height;
    }

    private static string Field(string line, string key)
    {
        int p = line.IndexOf(key,StringComparison.Ordinal);
        if (p < 0) return "";
        p += key.Length;
        int end = line.IndexOf('|',p);
        return end < 0 ? line[p..] : line[p..end];
    }
    private static double Number(string s) => double.TryParse(s, NumberStyles.Float, InvariantCulture, out var n)
        && double.IsFinite(n) ? n : 0;

    private async Task<Part> Analyze(string file, string? interval, Interrupt stop, Action<Step> report, long total)
    {
        stop.Check();
        var options = new ProcessStartInfo(executable) {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        void Args(params string[] args) { foreach (var arg in args) options.ArgumentList.Add(arg); }
        Args("-v","error","-protocol_whitelist","file","-f","mov","-threads",interval is null ? "8" : "4",
             "-select_streams","V:0");
        if (interval != null) Args("-read_intervals",interval);
        // Decoded frame PTS, not packet order or best_effort_timestamp.
        Args("-show_entries","frame=pts,pts_time,pict_type:stream=codec_name,width,height,duration,start_time,nb_frames:format=duration",
             "-of","compact",file);

        using var child = Process.Start(options) ?? throw new IOException("无法启动视频检查组件");
        child.StandardInput.Close();
        using var timeout = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token,stop.Token);
        void Kill() { try { if (!child.HasExited) child.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }
        using var reg = linked.Token.Register(Kill);
        var errors = new StringBuilder();
        async Task DrainError()
        {
            var buf = new char[2048];
            int n;
            while ((n = await child.StandardError.ReadAsync(buf.AsMemory()).ConfigureAwait(false)) > 0)
                if (errors.Length < 600) errors.Append(buf,0,Math.Min(n,600-errors.Length));
        }
        var drain = DrainError();
        var part = new Part();
        long? previous = null;
        double timeBefore = 0, formatDuration = 0;
        string typeBefore = "";
        var limit = TimeSpan.FromSeconds(90);
        timeout.CancelAfter(limit);
        try
        {
            while (await child.StandardOutput.ReadLineAsync(linked.Token).ConfigureAwait(false) is { } line)
            {
                if (stop.Paused)
                {
                    timeout.CancelAfter(Timeout.Infinite);
                    stop.Check();
                }
                timeout.CancelAfter(limit);
                if (line.StartsWith("stream|",StringComparison.Ordinal))
                {
                    part.Codec = Field(line,"|codec_name=");
                    int.TryParse(Field(line,"|width="),out part.Width);
                    int.TryParse(Field(line,"|height="),out part.Height);
                    long.TryParse(Field(line,"|nb_frames="),out part.Count);
                    part.Origin = Number(Field(line,"|start_time="));
                    part.Duration = Number(Field(line,"|duration="));
                }
                else if (line.StartsWith("format|",StringComparison.Ordinal))
                    formatDuration = Number(Field(line,"|duration="));
                else if (line.StartsWith("frame|",StringComparison.Ordinal))
                {
                    part.Frames++;
                    if (interval == null && part.Frames % 64 == 0)
                        report(new("全片解码",part.Frames,total,"帧"));
                    var type = Field(line,"|pict_type=");
                    if (type == "B") part.BFrames++;
                    if (!long.TryParse(Field(line,"|pts="),NumberStyles.Integer,InvariantCulture,out long pts) ||
                        !double.TryParse(Field(line,"|pts_time="),NumberStyles.Float,InvariantCulture,out double time) ||
                        !double.IsFinite(time))
                    {
                        part.Missing++;
                        previous = null;
                        continue;
                    }
                    part.Start ??= time;
                    if (pts < previous)
                    {
                        part.Backwards++;
                        if (typeBefore == "B") part.AfterB++;
                        part.MaxMs = Math.Max(part.MaxMs,Math.Round((timeBefore - time)*1000,3,MidpointRounding.AwayFromZero));
                        if (part.First.Length == 0)
                            part.First = FormattableString.Invariant($"{typeBefore} {timeBefore:0.######} s → {type} {time:0.######} s");
                    }
                    else if (pts == previous) part.Equal++;
                    previous = pts; typeBefore = type; timeBefore = time;
                }
            }
            await child.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            await drain.ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!stop.Token.IsCancellationRequested)
        {
            throw new TimeoutException("视频检查组件超过 90 秒没有输出");
        }
        finally
        {
            Kill();
            await child.WaitForExitAsync().ConfigureAwait(false);
            await drain.ConfigureAwait(false);
        }
        stop.Check();
        part.Error = string.Join(" ",errors.ToString().Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));
        if (part.Duration <= 0) part.Duration = formatDuration;
        if (interval == "%+#120" && child.ExitCode == 0 && part.Codec.Length > 0 && part.Frames == 0 && part.Error.Length == 0)
            return await Analyze(file,"%+#720",stop,report,total).ConfigureAwait(false);
        if (child.ExitCode != 0 || part.Codec.Length == 0 || part.Frames == 0)
        {
            if (part.Error.Contains("moov atom not found",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("缺少 MP4 索引（moov），请核对文件是否完整");
            throw new InvalidDataException(part.Error.Length > 0 ? part.Error : "未解码到视频帧");
        }
        return part;
    }

    public async Task<(VideoInfo Info, FrameStats Stats)> Inspect(string file, bool full, Interrupt stop,
        Action<Step> report, long total = 0)
    {
        report(full ? new("全片解码",0,total,"帧") : new("抽检片头",0,3,"段"));
        var first = await Analyze(file,full ? null : "%+#120",stop,report,total).ConfigureAwait(false);
        var parts = new List<Part> { first };
        var warnings = new HashSet<string>();
        if (first.Error.Length > 0) warnings.Add(first.Error);
        if (!full && !(first.Count is > 0 and <= 120))
        {
            if (first.Duration > 0)
            {
                foreach (var (fraction, done) in new[] { (0.5,1), (0.9,2) })
                {
                    report(new(done == 1 ? "抽检中段" : "抽检片尾",done,3,"段"));
                    string seek = (first.Origin + first.Duration * fraction).ToString("F6",InvariantCulture);
                    try
                    {
                        var p = await Analyze(file,seek+"%+#120",stop,report,total).ConfigureAwait(false);
                        if (p.Error.Length != 0) warnings.Add(p.Error);
                        if (p.Start == null || !parts.Any(s => s.Start == p.Start)) parts.Add(p);
                    }
                    catch (Exception e) when (e is IOException or InvalidDataException or TimeoutException)
                    { warnings.Add($"{seek} s 附近，{Reports.Error(e)}"); }
                }
            }
            else warnings.Add("时长未知，只检查了片头");
        }
        var stats = new FrameStats(parts.Sum(p => p.Frames),parts.Sum(p => p.BFrames),parts.Sum(p => p.Backwards),
            parts.Sum(p => p.AfterB),parts.Sum(p => p.Equal),parts.Sum(p => p.Missing),parts.Max(p => p.MaxMs),
            parts.FirstOrDefault(p => p.First.Length > 0)?.First ?? "",
            string.Join(" / ",parts.Select(p => p.Start?.ToString("0.######",InvariantCulture) ?? "?")),
            string.Join(" · ",warnings),first.Duration,first.Count);
        return (new(first.Codec,first.Width,first.Height),stats);
    }
}
