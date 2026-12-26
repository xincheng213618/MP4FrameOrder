using System.ComponentModel;
using System.IO;
using System.Windows;

namespace FrameOrder.Desktop;

public sealed class VideoRow(Result initial) : INotifyPropertyChanged
{
    private bool chosen = initial.CanRepair;
    private string? running;
    public Result Result { get; private set; } = initial;
    public bool FromDisk { get; set; }
    public string Name => Path.GetFileName(Result.File) is { Length:>0 } name ? name : Result.File;
    public string Subtitle => Result.State switch {
        Outcome.Fixed => Result.Output == Result.File ? Result.Note : "副本 · " + Result.Output,
        Outcome.Skipped or Outcome.Missing or Outcome.Failed or Outcome.Review or Outcome.Retry => Result.Note,
        Outcome.Fixable => Result.Note,
        _ => Path.GetDirectoryName(Result.File) ?? Result.File
    };
    public string Hint => Result.File + (Result.Note.Length > 0 ? Environment.NewLine + Result.Note : "");
    public string Resolution => Result.Video is {Width:>0, Height:>0} v ? $"{v.Width} × {v.Height}" : "—";
    public string Format => string.Join("  ·  ",new[] {
        Result.Video?.Codec switch {
            "avc1" or "h264" => "AVC", "hev1" or "hvc1" or "hevc" => "HEVC",
            string name => name.ToUpperInvariant(), _ => ""
        }, Result.Stamp == null ? "" : Reports.Size(Result.Stamp.Size)
    }.Where(x => x.Length > 0));
    public string FrameCount => Result.Stats?.Frames.ToString("N0") ?? "—";
    public string Count => Result.Stats == null ? "—" : Result.State == Outcome.Fixed ?
        $"{Result.Stats.Backwards:N0} → {Result.Verification?.Check.Backwards:N0}" : $"{Result.Stats.Backwards:N0}";
    public string Delay => Result.Stats is {MaxMs:>0} s ? $"{s.MaxMs:0.###} ms" : "—";
    public string Status => running ?? Result.Label;
    public bool CanChoose => Result.CanRepair && running == null;
    public Visibility ShowIcon => CanChoose ? Visibility.Collapsed : Visibility.Visible;
    public string Color => running != null ? "#395BCD" : Result.State switch {
        Outcome.Good or Outcome.Fixed => "#087563",
        Outcome.Fixable => "#B0520D",
        Outcome.Review => "#986016",
        Outcome.Failed or Outcome.Retry => "#BA3F49",
        _ => "#657189"
    };
    public string Tint => running != null ? "#E6EDFF" : Result.State switch {
        Outcome.Good or Outcome.Fixed => "#DFF6ED",
        Outcome.Fixable => "#FFF0DA",
        Outcome.Review => "#FFF4D6",
        Outcome.Failed or Outcome.Retry => "#FFE9ED",
        _ => "#EEF1F7"
    };
    public string CountColor => Result.Stats?.Backwards > 0 ? Color : "#546481";
    public bool Chosen
    {
        get => chosen;
        set { if (chosen != value) { chosen = value; Changed(nameof(Chosen)); } }
    }
    public void Update(Result result)
    {
        Result = result;
        FromDisk = false;
        chosen = result.CanRepair;
        running = null;
        Changed();
    }
    public void Running(string? label) { running = label; Changed(); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string property = "") => PropertyChanged?.Invoke(this,new(property));
}

internal sealed class LastSession : IDisposable
{
    private static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MP4FrameOrder");
    public static readonly string FileName = Path.Combine(Dir,"last.jsonl");
    public static bool Exists => new FileInfo(FileName) is { Exists:true, Length:>0 };
    private StreamWriter? writer;
    public string? Error { get; private set; }
    public static List<Result> Read()
    {
        var files = new Dictionary<string,Result>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in File.ReadLines(FileName))
        {
            try
            {
                if (System.Text.Json.JsonSerializer.Deserialize<Result>(line) is Result r && Path.IsPathFullyQualified(r.File))
                    files[r.File] = r;
            }
            catch (System.Text.Json.JsonException) { /* A crash can leave an incomplete last record. */ }
        }
        return files.Values.ToList();
    }
    public void Snapshot(IEnumerable<Result> rows)
    {
        Dispose();
        Error = null;
        string tmp = Path.Combine(Dir,Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(Dir);
            using (var output = new StreamWriter(new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)))
                foreach (var r in rows) output.WriteLine(System.Text.Json.JsonSerializer.Serialize(r));
            File.Move(tmp,FileName,true);
            writer = new StreamWriter(FileName,append:true) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = Reports.Error(ex);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }
    public void Record(Result r)
    {
        if (writer == null) return;
        try { writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(r)); }
        catch (IOException ex) { Error = Reports.Error(ex); Dispose(); }
    }
    public void Dispose()
    {
        try { writer?.Dispose(); } catch (IOException ex) { Error = Reports.Error(ex); }
        writer = null;
    }
}
