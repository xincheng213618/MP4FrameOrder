using FrameOrder;
using System.Diagnostics;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

string root = Directory.CreateTempSubdirectory("FrameOrder-test-").FullName;
Console.WriteLine(root);
if (args.Length == 0) throw new ArgumentException("需要传入 ffprobe.exe 的完整路径");
var engine = new Engine(Path.GetFullPath(args[0]));
bool keep = args.Contains("--keep");
int passes = 0;
void Test(bool value, string name)
{
    if (!value) throw new Exception($"FAIL {name}");
    Console.WriteLine($"  OK  {name}");
    passes++;
}
string PathOf(string name) => Path.Combine(root,name);
void Encode(string name, bool hevc = false, bool fast = false, bool noB = false)
{
    var proc = new ProcessStartInfo("ffmpeg") { CreateNoWindow = true, UseShellExecute = false };
    foreach (var s in new [] { "-v","error","-nostdin","-n","-f","lavfi","-i","testsrc2=size=160x96:rate=24:duration=25",
        "-f","lavfi","-i","sine=frequency=440:duration=25","-c:v",hevc ? "libx265" : "libx264","-threads","2",
        "-g","48","-bf",noB ? "0" : "3","-preset","veryfast","-sc_threshold","0",
        hevc ? "-x265-params" : "-x264-params", hevc ? "pools=2:log-level=error:repeat-headers=1" : "b-adapt=0:b-pyramid=none:scenecut=0",
        "-movflags",fast ? "+faststart" : "0","-f","mp4",PathOf(name) }) proc.ArgumentList.Add(s);
    using var child = Process.Start(proc)!;
    if (!child.WaitForExit(30000)) { child.Kill(true); throw new TimeoutException(); }
    if (child.ExitCode != 0) throw new Exception("ffmpeg 生成测试片失败");
}
int Offset(byte[] b, string key) => b.AsSpan().IndexOf(Encoding.ASCII.GetBytes(key));
byte[] WithoutCtts(string good)
{
    byte[] data = File.ReadAllBytes(PathOf(good));
    int pos = Offset(data,"ctts");
    if (pos < 0) throw new Exception("fixture has no ctts");
    "free"u8.CopyTo(data.AsSpan(pos));
    return data;
}
using var control = new Interrupt();
Task<Result> Scan(string name, ScanMode mode = ScanMode.Sample) =>
    engine.CheckAsync(PathOf(name),mode,control,_=>{});
Task<Result> Repair(Result r, SaveMode mode = SaveMode.Copy) => engine.RepairAsync(r,mode,control,_=>{});
try
{
    Encode("正常 B 帧.mp4");
    Encode("HEVC-fast.mp4",true,true);
    Encode("无 B 帧.mp4",noB:true);
    var avc = WithoutCtts("正常 B 帧.mp4");
    var hevc = WithoutCtts("HEVC-fast.mp4");
    File.WriteAllBytes(PathOf("缺少偏移表 A.mp4"),avc);
    File.WriteAllBytes(PathOf("缺少偏移表 B.m4v"),hevc);
    File.WriteAllBytes(PathOf("空文件.mp4"),[]);
    var normal = await Scan("正常 B 帧.mp4");
    Test(normal.State==Outcome.Good && normal.Stats is { BFrames:>0, Backwards:0 }, "B-frame control " + normal.Note);
    Test((await Scan("正常 B 帧.mp4",ScanMode.Quick)).State==Outcome.Skipped,"quick skips existing ctts");
    Test((await Scan("无 B 帧.mp4")).State==Outcome.Good,"no reordering");
    Test((await Scan("空文件.mp4")).State==Outcome.Failed,"empty input");
    var missing = await Scan("暂缺.mp4");
    Test(Enum.GetValues<Outcome>().Where(state=>new Result(missing.File,state).CanBulkRemove)
        .SequenceEqual([Outcome.Fixed,Outcome.Missing]),"only fixed and missing source records can be removed in bulk");
    Test(missing.State==Outcome.Missing && !missing.CanRepair && !missing.InCheckQueue &&
        Inputs.Expand([missing.File,missing.File],control).Single().Missing,"missing files never enter bulk retry");
    var bad = await Scan("缺少偏移表 A.mp4",ScanMode.Full);
    // The edit list of the damaged fixture hides one of 600 coded samples.
    Test(bad.CanRepair && bad.Stats is { Samples:600, Frames:599, Backwards:150, MaxMs:125 }, "detect full AVC " + bad.Note);
    var copy = await Repair(bad);
    Test(copy.State==Outcome.Fixed && copy.Verification is { Check.Frames:600, Check.Backwards:0 },
        "full verify " + copy.Note);
    Test(File.ReadAllBytes(bad.File).SequenceEqual(avc),"copy keeps original");
    Test((await Repair(bad)).State == Outcome.Retry,"protect existing copy");
    var absent = await Repair(bad with {File=missing.File},SaveMode.Replace);
    Test(absent.State==Outcome.Missing && !absent.CanRepair && !File.Exists(missing.File),
        "source disappeared between check and repair");
    var h = await Scan("缺少偏移表 B.m4v",ScanMode.Quick);
    Test(h.CanRepair,"detect HEVC " + h.Note);
    var saved = await Repair(h);
    Test(saved.State==Outcome.Fixed,"faststart and repeated HEVC parameter sets " + saved.Note);
    foreach (var item in new[] {copy,saved})
    {
        byte[] original = File.ReadAllBytes(item.File), result = File.ReadAllBytes(item.Output!);
        int p = Offset(original,"mdat")-4, n = ReadInt32BigEndian(original.AsSpan(p));
        Test(original.AsSpan(p,n).SequenceEqual(result.AsSpan(p,n)),"unchanged mdat "+ item.Video?.Codec);
    }
    var local = File.ReadAllBytes(PathOf("正常 B 帧.mp4"));
    int ctts = Offset(local,"ctts"), index = 0;
    for (int i=0; i<ReadInt32BigEndian(local.AsSpan(ctts+8));i++)
    {
        int p = ctts+12+8*i, n = ReadInt32BigEndian(local.AsSpan(p));
        if (index>=192 && n==1) { WriteInt32BigEndian(local.AsSpan(p+4),10000); break; }
        index+=n;
    }
    File.WriteAllBytes(PathOf("局部回退.mp4"),local);
    var partial = await Scan("局部回退.mp4");
    var whole = await Scan("局部回退.mp4",ScanMode.Full);
    Test(partial.State==Outcome.Good && whole.Stats?.Backwards==1 && whole.State==Outcome.Review,
        "local error only in full mode, no unsafe repair");
    File.WriteAllBytes(PathOf("替换测试.mp4"),avc);
    var replace = await Repair(await Scan("替换测试.mp4"),SaveMode.Replace);
    Test(replace.State==Outcome.Fixed && replace.File==replace.Output && !replace.Note.Contains("备份") &&
        (await Scan("替换测试.mp4",ScanMode.Full)).State==Outcome.Good,"replace " + replace.Note);
    File.WriteAllBytes(PathOf("改动.mp4"),avc);
    var stale = await Scan("改动.mp4");
    File.AppendAllText(stale.File,"x");
    Test((await Repair(stale,SaveMode.Replace)).State==Outcome.Failed && new FileInfo(stale.File).Length==avc.Length+1,"changed file");
    using (var cancel = new Interrupt())
    {
        try
        {
            await engine.RepairAsync(h,SaveMode.Replace,cancel,s=>{ if (s.Stage.Contains("校验")) cancel.Cancel(); });
            throw new Exception("cancel not respected");
        }
        catch (OperationCanceledException) { Test(File.ReadAllBytes(h.File).SequenceEqual(hevc),"cancel retains source"); }
    }
    using (var paused = new Interrupt())
    {
        paused.Pause();
        var scan = Task.Run(()=>engine.CheckAsync(h.File,ScanMode.Full,paused,_=>{}));
        await Task.Delay(120);
        Test(!scan.IsCompleted,"pause");
        paused.Resume();
        Test((await scan).CanRepair,"resume");
    }
    Test(!Directory.EnumerateFiles(root,".frameorder-*").Any(),"no partial files");
    Regression.Run(root,Path.GetFullPath(args[0]),Test);
    var paths = Inputs.Expand([root,root,h.File],control).Select(i=>i.Path).ToList();
    Test(paths.Count == paths.Distinct().Count() && !paths.Contains(copy.Output!),"dedup and skip generated copies");
    using var csv = new MemoryStream();
    Reports.WriteCsv(csv,[normal,bad,copy,whole,saved]);
    string text = Encoding.UTF8.GetString(csv.ToArray());
    Test(text[0]=='\ufeff' && text.Contains(copy.Verification!.Hash) && text.Contains("PTS回退次数"),"report");
    Console.WriteLine($"{passes} passed");
}
finally
{
    if (!keep)
    {
        foreach (var file in Directory.EnumerateFiles(root)) File.Delete(file);
        Directory.Delete(root);
    }
}
