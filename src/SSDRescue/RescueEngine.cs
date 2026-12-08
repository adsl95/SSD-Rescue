using System.Security.Cryptography;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace SSDRescue;

/// <summary>
/// Sequential, fail-closed rescue engine. Retry limits are per chunk, not global rounds.
/// Database errors are deliberately allowed to escape and stop the run.
/// </summary>
public sealed class RescueEngine
{
    private readonly TaskDatabase _db;
    public event Action<string>? Message;
    public event Action<string>? Current;
    public RescueEngine(TaskDatabase db) => _db = db;

    public Task ScanAsync(string source, CancellationToken ct)
    {
        const int batchSize = 500;
        var batch = new List<(string Relative, long Length, long Ticks)>(batchSize);
        long scanned = 0;
        foreach (string path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(path);
            if (!fi.Exists) continue;
            batch.Add((Path.GetRelativePath(source, path), fi.Length, fi.LastWriteTimeUtc.Ticks));
            scanned++;
            if (batch.Count >= batchSize)
            {
                _db.AddFilesBatch(batch);
                batch.Clear();
                if (scanned % 10000 == 0)
                    Message?.Invoke($"文件清单扫描中：已登记 {scanned:N0} 个文件");
            }
        }
        if (batch.Count > 0) _db.AddFilesBatch(batch);
        Message?.Invoke($"文件清单扫描完成：共登记 {scanned:N0} 个文件");
        return Task.CompletedTask;
    }

    public async Task RunAsync(string source, string target, int maxAttemptsPerChunk, CancellationToken ct)
    {
        if (maxAttemptsPerChunk < 1) throw new ArgumentOutOfRangeException(nameof(maxAttemptsPerChunk));
        const int pageSize = 128;
        var progressClock = Stopwatch.StartNew();
        long processedSinceNotice = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            // Exhausted chunks are retained in the database and never silently discarded.
            _db.MarkExhaustedChunks(maxAttemptsPerChunk);
            _db.MarkExhaustedFiles(maxAttemptsPerChunk);
            RetryState retry = _db.GetRetryState(maxAttemptsPerChunk);
            if (retry.Retryable == 0)
            {
                long finalizationPending = _db.CountFilesPendingFinalization(maxAttemptsPerChunk);
                if (finalizationPending > 0)
                {
                    long lastFinalizeId = 0;
                    while (true)
                    {
                        var finalizePage = _db.GetPendingFilesAfter(lastFinalizeId, pageSize, maxAttemptsPerChunk, DateTime.UtcNow);
                        if (finalizePage.Count == 0) break;
                        foreach (var f in finalizePage)
                        {
                            ct.ThrowIfCancellationRequested(); lastFinalizeId = f.Id;
                            Current?.Invoke(f.RelativePath);
                            var finalResult = await ProcessFileAsync(source, target, f, maxAttemptsPerChunk, ct);
                            if (finalResult is ProcessResult.SourceDisconnected or ProcessResult.TargetDisconnected)
                            {
                                Message?.Invoke(finalResult == ProcessResult.SourceDisconnected
                                    ? "源盘疑似掉线，已停止后续读取。请重新连接源盘后继续。"
                                    : "目标盘疑似掉线，已停止后续写入。请重新连接目标盘后继续。");
                                return;
                            }
                        }
                    }
                    continue;
                }
                long unverified = _db.CountUnverifiedChunks();
                if (unverified == 0)
                {
                    long exhaustedFiles = _db.CountRetryExhaustedFiles();
                    Message?.Invoke(exhaustedFiles == 0
                        ? "所有可读取文件均已完成 SHA-256 验证；源文件变化项目除外。"
                        : $"可读取数据处理结束；另有 {exhaustedFiles:N0} 个文件的区段或最终校验达到重试上限，数据仍保留且未标记成功。");
                    return;
                }
                _db.MarkExhaustedFiles(maxAttemptsPerChunk);
                Message?.Invoke($"自动重试已结束：仍有 {unverified:N0} 个区段未验证，其中已达到重试上限的区段已保留为 RetryExhausted。可调整重试上限或手动重新尝试。");
                return;
            }

            if (retry.DueNow == 0)
            {
                DateTime next = retry.NextRetryUtc ?? DateTime.UtcNow.AddSeconds(5);
                TimeSpan wait = next - DateTime.UtcNow;
                if (wait < TimeSpan.FromMilliseconds(250)) wait = TimeSpan.FromMilliseconds(250);
                if (wait > TimeSpan.FromSeconds(60)) wait = TimeSpan.FromSeconds(60);
                Message?.Invoke($"失败区段正在退避等待；可重试区段 {retry.Retryable:N0} 个，约 {wait.TotalSeconds:0} 秒后继续。");
                await Task.Delay(wait, ct);
                continue;
            }

            long lastId = 0;
            bool disconnected = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = _db.GetPendingFilesAfter(lastId, pageSize, maxAttemptsPerChunk, DateTime.UtcNow);
                if (page.Count == 0) break;
                foreach (var file in page)
                {
                    ct.ThrowIfCancellationRequested();
                    lastId = file.Id;
                    Current?.Invoke(file.RelativePath);
                    ProcessResult result = await ProcessFileAsync(source, target, file, maxAttemptsPerChunk, ct);
                    if (result is ProcessResult.SourceDisconnected or ProcessResult.TargetDisconnected) { disconnected = true; break; }
                    processedSinceNotice++;
                    if (processedSinceNotice >= 1000 || progressClock.Elapsed >= TimeSpan.FromSeconds(15))
                    {
                        Message?.Invoke($"处理进度：本轮累计处理 {processedSinceNotice:N0} 个文件；失败区段会按各自重试时间继续处理。");
                        processedSinceNotice = 0;
                        progressClock.Restart();
                    }
                }
                if (disconnected) break;
            }

            if (disconnected)
            {
                Message?.Invoke("源盘或目标盘疑似掉线，已停止后续 I/O。请重新连接磁盘后继续。");
                return;
            }
        }
    }

    private async Task<ProcessResult> ProcessFileAsync(string source, string target, RescueFile file, int maxAttempts, CancellationToken ct)
    {
        string src = SafePath.UnderRoot(source, file.RelativePath);
        string dst = SafePath.UnderRoot(target, file.RelativePath);
        string partial = dst + ".partial";
        try
        {
            if (IsDeviceGone(source))
            {
                Message?.Invoke("源盘当前不可访问，停止后续读取。");
                return ProcessResult.SourceDisconnected;
            }
            if (IsDeviceGone(target))
            {
                Message?.Invoke("目标盘当前不可访问，停止后续写入。");
                return ProcessResult.TargetDisconnected;
            }
            var fi = new FileInfo(src);
            if (!fi.Exists)
            {
                _db.MarkFile(file.Id, "SourceChanged", null, "扫描后源文件不存在");
                Message?.Invoke($"源文件不存在：{file.RelativePath}");
                return ProcessResult.Failed;
            }
            if (fi.Length != file.Length || fi.LastWriteTimeUtc.Ticks != file.LastWriteTicks)
            {
                _db.MarkFile(file.Id, "SourceChanged", null, "扫描后源文件大小或修改时间发生变化");
                Message?.Invoke($"源文件已变化，跳过：{file.RelativePath}");
                return ProcessResult.Failed;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            // If all chunks were already committed and the process crashed after the
            // final rename but before the DB commit, verify the final destination in place.
            bool chunksWereVerified = _db.AllChunksVerified(file.Id);
            bool verifyExistingDestination = file.Length > 0 && chunksWereVerified && !File.Exists(partial) && File.Exists(dst);
            if (!verifyExistingDestination)
            {
                using var create = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                if (create.Length != file.Length) create.SetLength(file.Length);
            }

            foreach (var chunk in _db.GetPendingChunks(file.Id, maxAttempts, DateTime.UtcNow))
            {
                ct.ThrowIfCancellationRequested();
                DateTime chunkAttemptStarted = DateTime.UtcNow;
                try
                {
                    Current?.Invoke($"{file.RelativePath} — 区段偏移 {FormatBytes(chunk.Offset)} / 大小 {FormatBytes(chunk.Length)}");
                    await CopyChunkAsync(src, partial, file, chunk, ct);
                    _db.FinishChunk(file.Id, chunk.Id, "Verified", null, chunkAttemptStarted);
                }
                catch (SqliteException) { throw; }
                catch (InvalidOperationException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // FinishChunk is a database durability boundary. If it fails, let the
                    // database exception escape rather than continuing with uncertain state.
                    _db.FinishChunk(file.Id, chunk.Id, "Failed", ex.Message, chunkAttemptStarted);
                    Message?.Invoke($"区段读取/校验失败，稍后重试：{file.RelativePath} / 偏移 {chunk.Offset} / {ex.Message}");
                    if (IsDeviceGone(source)) return ProcessResult.SourceDisconnected;
                    if (IsDeviceGone(target)) return ProcessResult.TargetDisconnected;
                }
            }

            if (!_db.AllChunksVerified(file.Id))
            {
                _db.MarkFile(file.Id, "SegmentFailed", null, "仍有未成功读取的区段；将按区段重试策略继续");
                return ProcessResult.Failed;
            }

            var after = new FileInfo(src);
            if (!after.Exists || after.Length != file.Length || after.LastWriteTimeUtc.Ticks != file.LastWriteTicks)
            {
                _db.MarkFile(file.Id, "SourceChanged", null, "复制期间源文件发生变化");
                Message?.Invoke($"源文件在复制期间发生变化：{file.RelativePath}");
                return ProcessResult.Failed;
            }

            string candidate = File.Exists(partial) ? partial : dst;
            if (!File.Exists(candidate)) throw new FileNotFoundException("待校验的目标临时文件和正式文件均不存在", partial);
            string sourceHash = await HashAsync(src, ct);
            string targetHash = await HashAsync(candidate, ct);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(sourceHash), Convert.FromHexString(targetHash)))
            {
                bool anyBad = false;
                foreach (var chunk in _db.GetAllChunks(file.Id))
                {
                    ct.ThrowIfCancellationRequested();
                    string a = await HashRangeAsync(src, chunk.Offset, chunk.Length, ct);
                    string b = await HashRangeAsync(candidate, chunk.Offset, chunk.Length, ct);
                    if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                    {
                        _db.MarkBadChunk(chunk.Id, "整文件校验后区段回读 SHA-256 不匹配");
                        anyBad = true;
                    }
                }
                if (anyBad)
                {
                    _db.RecordFileLevelFailure(file.Id, "部分区段回读校验失败，保留其他已验证区段");
                    Message?.Invoke($"整文件校验发现区段差异，将重试对应区段：{file.RelativePath}");
                    return ProcessResult.Failed;
                }
                _db.MarkAllChunksFailed(file.Id, "整文件 SHA-256 不匹配，重新读取此文件全部区段");
                _db.RecordFileLevelFailure(file.Id, "整体 SHA-256 不匹配，已安排重新读取全部区段");
                Message?.Invoke($"整文件 SHA-256 不匹配，未能定位具体区段：{file.RelativePath}");
                return ProcessResult.Failed;
            }

            var finalInfo = new FileInfo(src);
            if (!finalInfo.Exists || finalInfo.Length != file.Length || finalInfo.LastWriteTimeUtc.Ticks != file.LastWriteTicks)
            {
                _db.MarkFile(file.Id, "SourceChanged", null, "最终验证时源文件发生变化");
                return ProcessResult.Failed;
            }

            if (string.Equals(candidate, partial, StringComparison.OrdinalIgnoreCase))
            {
                string? backup = null;
                if (File.Exists(dst))
                {
                    backup = dst + ".previous-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
                    File.Move(dst, backup);
                }
                try { File.Move(partial, dst); }
                catch
                {
                    if (backup is not null && !File.Exists(dst) && File.Exists(backup)) File.Move(backup, dst);
                    throw;
                }
            }
            File.SetLastWriteTimeUtc(dst, finalInfo.LastWriteTimeUtc);
            _db.CompleteFileVerification(file.Id, targetHash);
            return ProcessResult.Verified;
        }
        catch (OperationCanceledException) { throw; }
        catch (SqliteException) { throw; }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex)
        {
            _db.RecordFileLevelFailure(file.Id, ex.Message);
            Message?.Invoke($"文件处理失败：{file.RelativePath} / {ex.Message}");
            if (IsDeviceGone(source)) return ProcessResult.SourceDisconnected;
            if (IsDeviceGone(target)) return ProcessResult.TargetDisconnected;
            return ProcessResult.Failed;
        }
    }

    private async Task CopyChunkAsync(string source, string partial, RescueFile file, RescueChunk chunk, CancellationToken ct)
    {
        string expected;
        using (var sourceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess))
        using (var output = new FileStream(partial, FileMode.Open, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess))
        {
            input.Position = chunk.Offset; output.Position = chunk.Offset;
            byte[] buffer = new byte[1024 * 1024]; int remaining = chunk.Length;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int want = Math.Min(buffer.Length, remaining);
                int n = await input.ReadAsync(buffer.AsMemory(0, want), ct);
                if (n <= 0) throw new EndOfStreamException("读取区段时源文件提前结束");
                sourceHash.AppendData(buffer, 0, n);
                await output.WriteAsync(buffer.AsMemory(0, n), ct);
                remaining -= n;
            }
            await output.FlushAsync(ct); output.Flush(true);
            expected = Convert.ToHexString(sourceHash.GetHashAndReset());
        }
        string actual = await HashRangeAsync(partial, chunk.Offset, chunk.Length, ct);
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new IOException("区段写入后回读 SHA-256 不匹配");
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        return Convert.ToHexString(await sha.ComputeHashAsync(fs, ct));
    }

    private static async Task<string> HashRangeAsync(string path, long offset, int length, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
        fs.Position = offset;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] b = new byte[1024 * 1024]; int left = length;
        while (left > 0)
        {
            ct.ThrowIfCancellationRequested();
            int n = await fs.ReadAsync(b.AsMemory(0, Math.Min(b.Length, left)), ct);
            if (n <= 0) throw new EndOfStreamException("区段回读提前结束");
            sha.AppendData(b, 0, n); left -= n;
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static bool IsDeviceGone(string source)
    {
        try { return !Directory.Exists(Path.GetPathRoot(Path.GetFullPath(source))!); }
        catch { return true; }
    }
    private static string FormatBytes(long n) => $"{n / 1024.0 / 1024.0:0.##} MiB";
    private enum ProcessResult { Verified, Failed, SourceDisconnected, TargetDisconnected }
}
