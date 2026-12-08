using System.Security.Cryptography;
using System.Diagnostics;

namespace SSDRescue;

public sealed class RescueEngine
{
    private readonly TaskDatabase _db;
    public event Action<string>? Message;
    public event Action<string>? Current;
    public RescueEngine(TaskDatabase db) => _db=db;

    public Task ScanAsync(string source,CancellationToken ct)
    {
        const int batchSize = 500;
        var batch = new List<(string Relative, long Length, long Ticks)>(batchSize);
        long scanned = 0;
        foreach (string path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists)
                {
                    batch.Add((Path.GetRelativePath(source, path), fi.Length, fi.LastWriteTimeUtc.Ticks));
                    scanned++;
                }
                if (batch.Count >= batchSize)
                {
                    _db.AddFilesBatch(batch);
                    batch.Clear();
                    if (scanned % 10000 == 0)
                        Message?.Invoke($"文件清单扫描中：已登记 {scanned:N0} 个文件");
                }
            }
            catch (Exception ex)
            {
                Message?.Invoke($"文件清单扫描遇到错误，任务不会被标记为扫描完成：{path} / {ex.Message}");
                throw;
            }
        }
        if (batch.Count > 0) _db.AddFilesBatch(batch);
        Message?.Invoke($"文件清单扫描完成：共登记 {scanned:N0} 个文件");
        return Task.CompletedTask;
    }

    public async Task RunAsync(string source,string target,CancellationToken ct)
    {
        const int maxRounds = 100;
        const int pageSize = 256;
        var lastProgressNotice = Stopwatch.StartNew();

        for (int round = 1; round <= maxRounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            long lastId = 0;
            int successes = 0;
            bool disconnected = false;
            int processed = 0;
            Message?.Invoke($"第 {round} 轮：开始处理尚未验证的文件。");

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = _db.GetPendingFilesAfter(lastId, pageSize);
                if (page.Count == 0) break;

                foreach (var file in page)
                {
                    ct.ThrowIfCancellationRequested();
                    lastId = file.Id;
                    Current?.Invoke(file.RelativePath);
                    var result = await ProcessFileAsync(source, target, file, ct);
                    if (result == ProcessResult.Disconnected) { disconnected = true; break; }
                    if (result == ProcessResult.Verified) successes++;
                    processed++;
                    if (processed % 1000 == 0)
                        Message?.Invoke($"处理进度：本轮已处理 {processed:N0} 个文件，成功验证 {successes:N0} 个");
                }
                if (disconnected) break;
            }

            if (disconnected)
            {
                Message?.Invoke("源盘疑似掉线，已停止后续读取。请重新连接磁盘后继续。");
                return;
            }

            // No pending rows remain; this avoids loading millions of records into memory.
            if (_db.GetPendingFilesAfter(0, 1).Count == 0)
            {
                Message?.Invoke("所有文件均已完成 SHA-256 验证，或已标记为源文件变化。");
                return;
            }

            if (successes == 0)
            {
                Message?.Invoke("本轮没有新增成功文件，5 秒后重新检查失败项目。");
                await Task.Delay(5000, ct);
            }
            else
            {
                await Task.Delay(500, ct);
            }
        }
        Message?.Invoke("达到 100 轮重试上限。未完成区段仍保存在任务数据库中，可稍后继续。");
    }

    private async Task<ProcessResult> ProcessFileAsync(string source,string target,RescueFile file,CancellationToken ct)
    {
        string src=SafePath.UnderRoot(source,file.RelativePath);
        string dst=SafePath.UnderRoot(target,file.RelativePath);
        string partial=dst+".partial";
        try
        {
            var fi=new FileInfo(src);
            if(!fi.Exists){_db.MarkFile(file.Id,"Failed",null,"源文件不存在");Message?.Invoke($"源文件不存在：{file.RelativePath}");return ProcessResult.Failed;}
            if(fi.Length!=file.Length || fi.LastWriteTimeUtc.Ticks!=file.LastWriteTicks)
            {_db.MarkFile(file.Id,"SourceChanged",null,"扫描后源文件大小或修改时间发生变化");Message?.Invoke($"源文件已变化，跳过：{file.RelativePath}");return ProcessResult.Failed;}

            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            // Keep all already recovered ranges. SetLength only establishes the expected
            // logical file length; missing ranges are never considered complete.
            using(var create=new FileStream(partial,FileMode.OpenOrCreate,FileAccess.Write,FileShare.None))
                if(create.Length!=file.Length) create.SetLength(file.Length);

            foreach(var chunk in _db.GetPendingChunks(file.Id))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    Current?.Invoke($"{file.RelativePath} — 区段偏移 {FormatBytes(chunk.Offset)} / 大小 {FormatBytes(chunk.Length)}");
                    await CopyChunkAsync(src,partial,file,chunk,ct);
                    _db.FinishChunk(chunk.Id,"Verified",null);
                    Message?.Invoke($"区段完成：{file.RelativePath} [{FormatBytes(chunk.Offset)} + {FormatBytes(chunk.Length)}]");
                }
                catch(OperationCanceledException){_db.FinishChunk(chunk.Id,"Paused","用户暂停");throw;}
                catch(Exception ex)
                {
                    _db.FinishChunk(chunk.Id,"Failed",ex.Message);
                    Message?.Invoke($"区段失败（稍后重试）：{file.RelativePath} / 偏移 {chunk.Offset} / {ex.Message}");
                    if(IsDeviceGone(source)) return ProcessResult.Disconnected;
                }
            }

            if(!_db.AllChunksVerified(file.Id))
            {
                _db.MarkFile(file.Id,"SegmentFailed",null,"仍有未成功读取的区段");
                return ProcessResult.Failed;
            }

            // Confirm the source did not change during the copy, then compare full hashes.
            var after=new FileInfo(src);
            if(!after.Exists || after.Length!=file.Length || after.LastWriteTimeUtc.Ticks!=file.LastWriteTicks)
            {_db.MarkFile(file.Id,"SourceChanged",null,"复制期间源文件发生变化");return ProcessResult.Failed;}

            string sourceHash=await HashAsync(src,ct);
            string targetHash=await HashAsync(partial,ct);
            if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(sourceHash),Convert.FromHexString(targetHash)))
            {
                // Diagnose per-range instead of throwing away every good chunk.
                bool anyBad=false;
                foreach(var chunk in GetAllChunks(file.Id))
                {
                    ct.ThrowIfCancellationRequested();
                    string a=await HashRangeAsync(src,chunk.Offset,chunk.Length,ct);
                    string b=await HashRangeAsync(partial,chunk.Offset,chunk.Length,ct);
                    if(!string.Equals(a,b,StringComparison.OrdinalIgnoreCase))
                    { _db.MarkBadChunk(chunk.Id,"区段回读 SHA-256 不匹配"); anyBad=true; }
                }
                if(anyBad){_db.MarkFile(file.Id,"SegmentFailed",null,"部分区段回读校验失败，保留其他已验证区段");return ProcessResult.Failed;}
                _db.MarkFile(file.Id,"VerifyFailed",null,"整体 SHA-256 不匹配，但分段比较未定位到差异");
                return ProcessResult.Failed;
            }

            var finalInfo=new FileInfo(src);
            if(!finalInfo.Exists || finalInfo.Length!=file.Length || finalInfo.LastWriteTimeUtc.Ticks!=file.LastWriteTicks)
            {_db.MarkFile(file.Id,"SourceChanged",null,"最终验证时源文件发生变化");return ProcessResult.Failed;}

            // Never delete a previously existing destination until the replacement is verified.
            string? backup=null;
            if(File.Exists(dst))
            {
                backup=dst+".previous-"+DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
                File.Move(dst,backup);
            }
            try
            {
                File.Move(partial,dst);
                File.SetLastWriteTimeUtc(dst,finalInfo.LastWriteTimeUtc);
                _db.MarkFile(file.Id,"Verified",targetHash);
                Message?.Invoke($"文件验证成功：{file.RelativePath}");
                return ProcessResult.Verified;
            }
            catch
            {
                if(backup is not null && !File.Exists(dst) && File.Exists(backup)) File.Move(backup,dst);
                throw;
            }
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex)
        {
            _db.MarkFile(file.Id,"Failed",null,ex.Message);
            Message?.Invoke($"文件处理失败：{file.RelativePath} / {ex.Message}");
            return IsDeviceGone(source)?ProcessResult.Disconnected:ProcessResult.Failed;
        }
    }

    private async Task CopyChunkAsync(string source,string partial,RescueFile file,RescueChunk chunk,CancellationToken ct)
    {
        _db.StartAttempt(file.Id,chunk.Id);
        string expected;
        using (var sourceHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        using (var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,1024*1024,FileOptions.Asynchronous|FileOptions.RandomAccess))
        using (var output=new FileStream(partial,FileMode.Open,FileAccess.Write,FileShare.None,1024*1024,FileOptions.Asynchronous|FileOptions.RandomAccess))
        {
            input.Position=chunk.Offset; output.Position=chunk.Offset;
            byte[] buffer=new byte[1024*1024]; int remaining=chunk.Length;
            while(remaining>0)
            {
                ct.ThrowIfCancellationRequested();
                int want=Math.Min(buffer.Length,remaining);
                int n=await input.ReadAsync(buffer.AsMemory(0,want),ct);
                if(n<=0) throw new EndOfStreamException("读取区段时源文件提前结束");
                sourceHash.AppendData(buffer,0,n);
                await output.WriteAsync(buffer.AsMemory(0,n),ct);
                remaining-=n;
            }
            await output.FlushAsync(ct); output.Flush(true);
            expected=Convert.ToHexString(sourceHash.GetHashAndReset());
        }
        // The exclusive writer is closed before opening a reader for read-back verification.
        string actual=await HashRangeAsync(partial,chunk.Offset,chunk.Length,ct);
        if(!string.Equals(expected,actual,StringComparison.OrdinalIgnoreCase))
            throw new IOException("区段写入后回读 SHA-256 不匹配");
    }

    private List<RescueChunk> GetAllChunks(long fileId) => _db.GetAllChunks(fileId);

    private static async Task<string> HashAsync(string path,CancellationToken ct)
    {using var fs=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);using var sha=SHA256.Create();return Convert.ToHexString(await sha.ComputeHashAsync(fs,ct));}

    private static async Task<string> HashRangeAsync(string path,long offset,int length,CancellationToken ct)
    {
        using var fs=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,1024*1024,FileOptions.Asynchronous|FileOptions.RandomAccess);
        fs.Position=offset;using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] b=new byte[1024*1024];int left=length;
        while(left>0){ct.ThrowIfCancellationRequested();int n=await fs.ReadAsync(b.AsMemory(0,Math.Min(b.Length,left)),ct);if(n<=0)throw new EndOfStreamException("区段回读提前结束");sha.AppendData(b,0,n);left-=n;}
        return Convert.ToHexString(sha.GetHashAndReset());
    }
    private static bool IsDeviceGone(string source){try{return Directory.Exists(Path.GetPathRoot(Path.GetFullPath(source))! )==false;}catch{return true;}}
    private static string FormatBytes(long n)=>$"{n/1024.0/1024.0:0.##} MiB";
    private enum ProcessResult{Verified,Failed,Disconnected}
}
