namespace FrameOrder;

public sealed class Engine
{
    private readonly Probe probe;
    public Engine(string executable)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FileNotFoundException("未找到组件文件夹中的 ffprobe.exe",executable);
        probe = new Probe(executable);
    }

    public async Task<Result> CheckAsync(string file, ScanMode mode, Interrupt stop, Action<Step> report)
    {
        var result = new Result(file,Mode:mode);
        try
        {
            stop.Check();
            report(new("读取 MP4 索引"));
            Storage.RequireRegular(file);
            using var source = File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
            var stamp = Storage.Identify(source);
            result = result with { Stamp = stamp };
            if (stamp.Size == 0) throw new InvalidDataException("文件为空");
            VideoInfo? info = null;
            long total = 0;
            string? restriction;
            try
            {
                var index = new Mp4Index(source,true);
                info = index.Describe();
                total = index.SampleCount;
                restriction = info.Restriction;
            }
            catch (Unsupported e) { restriction = e.Message; }
            result = result with { Video = info };
            if (mode == ScanMode.Quick && info != null && restriction != null)
                return result with { State=Outcome.Skipped, Note=restriction + "，未解码" };
            var (actual,stats) = await probe.Inspect(file,mode == ScanMode.Full,stop,report,total).ConfigureAwait(false);
            stop.Check();
            Storage.Match(file,stamp);
            result = result with { Video = info ?? actual with { Restriction=restriction }, Stats = stats };
            var notes = new List<string>();
            if (stats.Backwards > 0) notes.Add("首次回退 " + stats.First);
            if (stats.Equal > 0) notes.Add($"相邻时间戳相同 {stats.Equal:N0} 次");
            if (stats.Missing > 0) notes.Add($"缺少时间戳 {stats.Missing:N0} 帧");
            if (stats.Warning.Length > 0) notes.Add(stats.Warning);
            if (stats.Backwards > 0 && restriction != null) notes.Add(restriction);
            Outcome outcome = stats.Questionable ? Outcome.Review : stats.Backwards == 0 ? Outcome.Good :
                restriction == null ? Outcome.Fixable : Outcome.Review;
            if (outcome == Outcome.Good) notes.Add(mode == ScanMode.Full ? "全片未发现 PTS 回退" : "抽检段未发现 PTS 回退");
            if (outcome == Outcome.Fixable) notes.Add("缺少显示偏移表，可尝试修复");
            return result with { State=outcome, Note=string.Join(" · ",notes) };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException && !File.Exists(file))
        { return result with { State=Outcome.Missing, Note="源文件不存在，已退出重试。恢复后请重新添加。" }; }
        catch (Exception e) when (e is not OutOfMemoryException)
        { return result with { State=Outcome.Failed, Note=Reports.Error(e) }; }
    }

    private static bool Transient(Exception e) => e is CopyMismatch ||
        (e is IOException && (e.HResult & 0xffff) is 54 or 59 or 64 or 121 or 1231 or 1232 or 1236);

    public async Task<Result> RepairAsync(Result job, SaveMode save, Interrupt stop, Action<Step> report)
    {
        if (!job.CanRepair || job.Stamp == null || job.Stats is not { Backwards:>0, Questionable:false })
            throw new InvalidOperationException("请先检查文件并选择可修复的 PTS 回退项");
        for (int attempt = 0; ; attempt++)
        {
            stop.Check();
            try
            {
                var fixedFile = await CreateVerified(job,save,stop,step =>
                    report(attempt == 0 ? step : step with { Stage="重试 1/1 · " + step.Stage })).ConfigureAwait(false);
                return attempt == 0 || fixedFile.State != Outcome.Fixed ? fixedFile :
                    fixedFile with { Note="重试通过 · " + fixedFile.Note };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException && !File.Exists(job.File))
            { return job with { State=Outcome.Missing, Note="源文件不存在，已退出重试。恢复后请重新添加。" }; }
            catch (Unsupported e) { return job with { State=Outcome.Skipped, Note=e.Message + "，保留原片" }; }
            catch (UnstableSource e) { return job with { State=Outcome.Review, Note=e.Message }; }
            catch (Exception e) when (attempt == 0 && Transient(e))
            {
                report(new("副本校验或网络异常，准备重试"));
                await Task.Delay(1500,stop.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                bool stale = e is FileNotFoundException or DirectoryNotFoundException ||
                    e is InvalidDataException && e.Message.Contains("请重新检查");
                return job with { State=stale ? Outcome.Failed : Outcome.Retry,
                    Note=(attempt > 0 ? "已重试一次 · " : "") + Reports.Error(e) };
            }
        }
    }

    private async Task<Result> CreateVerified(Result job, SaveMode save, Interrupt stop, Action<Step> report)
    {
        string file = job.File, dir = Path.GetDirectoryName(file)!;
        var stamp = job.Stamp!;
        Storage.RequireRegular(file);
        bool replace = save == SaveMode.Replace;
        string destination = replace ? file : Storage.CopyName(file);
        if (!replace && Path.Exists(destination))
            throw new IOException("同名修复副本已存在，未覆盖。请先核对或移走副本");
        if (replace && File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly))
            throw new IOException("原文件只读，请选择生成副本");
        string temp = Path.Combine(dir,$".frameorder-{Guid.NewGuid():N}.part");
        FileStamp? owner = null;
        try
        {
            report(new("核对原片身份"));
            (int Count, int Moved, CopyProof Proof) rebuilt;
            FrameStats verified;
            FileStamp sealedFile;
            using (var input = File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if (Storage.Identify(input,replace) != stamp)
                    throw new InvalidDataException("原片已变化，请重新检查");
                Storage.CheckFree(dir,stamp.Size);
                var index = new Mp4Index(input,false);
                stop.Check();
                using (var output = File.Open(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
                {
                    owner = Storage.Identify(output);
                    rebuilt = index.Rebuild(output,stop,report);
                }
                stop.Check();
                using var check = File.Open(temp,FileMode.Open,FileAccess.Read,FileShare.Read);
                sealedFile = Storage.Identify(check,true);
                if (!Storage.SameFile(sealedFile,owner)) throw new InvalidDataException("临时副本身份已变化");
                rebuilt.Proof.Verify(check,false,stop,report);
                if (replace)
                {
                    using var sourceCheck = File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
                    if (Storage.Identify(sourceCheck,true) != stamp) throw new UnstableSource();
                    rebuilt.Proof.Verify(sourceCheck,true,stop,report);
                }
                var (info,stats) = await probe.Inspect(temp,job.Mode == ScanMode.Full,stop,
                    s => report(s with { Stage="复检副本 · " + s.Stage }),rebuilt.Count).ConfigureAwait(false);
                verified = stats;
                if (!stats.Clean || stats.Samples != rebuilt.Count || stats.Samples != job.Stats!.Samples ||
                    (job.Stats.Duration > 0 && Math.Abs(stats.Duration-job.Stats.Duration) > 0.002) ||
                    (job.Video is { } v && (v.Width != info.Width || v.Height != info.Height)))
                    throw new InvalidDataException("副本帧序、帧数、分辨率或时长复检未通过，保留原片");
                if (Storage.Identify(input) != stamp) throw new InvalidDataException("原片已变化，请重新检查");
                if (Storage.Identify(check,true) != sealedFile) throw new InvalidDataException("副本已变化，保留原片");
                stop.Check();
            }
            // No cancellation inside the atomic publish. Never expose a partial result.
            report(new(replace ? "原位替换" : "保存修复副本"));
            stop.Check();
            var (state,message) = Storage.Publish(file,stamp,temp,sealedFile,save);
            if (state != Outcome.Fixed) return job with { State=state, Note=message };
            owner = null;
            return job with { State=state, Note=message, Output=destination,
                Verification=new(rebuilt.Count,rebuilt.Moved,rebuilt.Proof.Hash,verified) };
        }
        finally
        {
            if (owner != null && !Storage.DeleteOwned(temp,owner,false))
                throw new IOException("临时文件未能安全清理，请核对 " + temp);
        }
    }
}
