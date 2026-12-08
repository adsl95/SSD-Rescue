namespace SSDRescue;

public sealed record RescueTask(string Id, string Name, string Source, string Target,
    uint SourceSerial, string VolumeLabel, string CreatedUtc);

public sealed record RescueFile(long Id, string RelativePath, long Length,
    long LastWriteTicks, string Status, string? Sha256);

public sealed record RescueChunk(long Id, long FileId, long Offset, int Length,
    string Status, int Attempts);

public sealed record TaskCounters(int Files, int Verified, int Pending, int Failed,
    int ChunksTotal, int ChunksVerified, int ChunksFailed, int ChunksRetryExhausted, int FilesRetryExhausted);

public sealed record RetryState(long Retryable, long DueNow, long Exhausted, DateTime? NextRetryUtc);
