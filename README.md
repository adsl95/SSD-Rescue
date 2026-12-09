# SSD-Rescue V3.1 (development preview)

Windows 10/11 x64, .NET 8 WinForms. V3.1 builds on the V3 segmented rescue design, with emphasis on very large file counts, durable task state, and independent retries.

## Main behavior

- 64 MiB chunk-based rescue. A failed chunk does not stop later chunks in the same file or later files. Successfully verified chunks are retained.
- Each chunk is flushed and read back with SHA-256 before it is marked verified. A file is promoted only after every chunk is verified and whole-file source/target SHA-256 values match.
- Chunk attempt counts and status are committed together after each read attempt completes. If the process exits mid-read before that commit, the chunk remains in its previous retryable state and is read again; an incomplete read is not falsely counted as a completed attempt. If a final rename completed but the database update did not, the existing destination file is re-hashed before deciding whether it can be marked verified.
- Retries are per chunk, not a global number of task-wide rounds. The default is 100 total attempts per chunk (the first read counts as attempt 1); selectable limits are 50, 100, 200, and 500. Each failed chunk is scheduled with persisted backoff (5, 10, 20, 40, then 60 seconds). Other files and chunks continue while one chunk waits.
- File-level preparation/finalization errors also have a bounded per-file retry counter and persisted backoff. Source-changed files are excluded from automatic retry and are never marked verified. Source and target volume availability are checked so a dropped volume stops the run instead of walking through and misclassifying every remaining source file.
- Exhausted chunks/files remain recorded as `RetryExhausted`; the user can explicitly reset exhausted items. Verified chunks are not reset.
- Scan metadata is written in batches of 500 files in a single SQLite transaction per batch. Interrupted scans leave `scan_complete` false and can be resumed; files whose length or last-write timestamp changed during a rescan have their chunk map rebuilt.
- File processing is paged. The file grid uses virtual mode and loads small pages on demand rather than binding all file records at once. A sparse page-to-first-ID index avoids increasingly expensive large `OFFSET` scans when browsing millions of rows.
- Routine success messages are not written one-by-one to the log. Failures and operational summaries are persisted to a per-task log; the in-memory UI log queue is bounded.
- SQLite uses WAL, `synchronous=FULL`, foreign keys, a 30-second busy timeout, and indexes for task/chunk/retry lookups. Chunk status and attempt count are committed together; detailed attempt rows are retained for failures, while successful attempts are summarized in the chunk counter. Database exceptions stop the rescue run rather than being treated as ordinary read errors.
- The UI includes a retry-limit setting, an explicit reset for exhausted items, and an SQLite `integrity_check` command (run only while the task is stopped).
- Multiple named tasks and a global catalog remain supported. AppData is the default database location; portable mode remains available.
- GitHub Actions publishes self-contained and framework-dependent packages.

## Database and compatibility

V3.1 is a development-stage database revision. Existing test tasks are not important and should not be used as the basis for a production recovery. The V2 importer has been removed. Although the database initializer adds the new V3.1 columns when possible, create a fresh test task and verify it before production use. Do not manually delete SQLite `-wal` or `-shm` sidecar files while the application is open.

## Important limitations

- This package has **not been compiled with the .NET SDK in the authoring environment** and has not been run on a Windows machine. GitHub Actions must confirm both publish configurations before testing.
- The source does not claim a successful two-million-file stress test. Test progressively with disposable data: 18,000 files, then 100,000 or more, then a representative large directory tree.
- SQLite `FULL` synchronization and WAL improve recovery from process/system interruption but cannot protect against physical failure of the database disk, filesystem corruption, defective storage firmware, or hardware that does not honor flush commands.
- Windows storage-driver I/O can become stuck below .NET cancellation. Do not assume a timeout can safely cancel a kernel-level disk request.
- A directory enumeration error stops the scan; the scan is not marked complete. Resolve the access/device issue and resume scanning before copying starts.
- The AppData/portable switch selects a different catalog; it does not move or merge existing tasks.

## Build

```powershell
dotnet publish src/SSDRescue/SSDRescue.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/self-contained

dotnet publish src/SSDRescue/SSDRescue.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/framework-dependent
```

The framework-dependent package requires the .NET 8 Desktop Runtime on the target computer.

## Data safety

The program does not intentionally write to the source. Do not run TRIM, secure erase, format, repair, or destructive disk operations on the source during recovery. Treat `.partial` files as potentially valuable recovered data. Keep the separate backup drive after verification.


### Scan access handling
When scanning a volume root, SSD-Rescue excludes only the root-level `System Volume Information` and `$RECYCLE.BIN` folders. Other inaccessible paths are recorded in the task database and log. If any such issue is found, copying is blocked until the path is reviewed and a subsequent scan completes without unresolved issues.
