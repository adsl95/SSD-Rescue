# SSD-Rescue V3 (development preview)

Windows 10/11 x64, .NET 8 WinForms. This is a first V3 implementation based on the V2 source supplied in the previous project discussion.

## Included in this preview

- User-named tasks with editable names; automatic suggestion uses the selected folder name and the source volume label.
- Empty volume labels are represented in the suggested name as `本地磁盘 (盘符:)`; the actual stored volume label remains empty.
- Multiple saved tasks, each with a GUID identity and its own SQLite task database; a small catalog indexes the tasks.
- Source volume serial is checked before resuming a task.
- 64 MiB chunk-based rescue. A failed chunk does not stop later chunks in the same file. Successful chunks are retained and only failed/incomplete chunks are retried.
- Each chunk is flushed and read back with SHA-256 before it is marked verified. A file is promoted from `.partial` only after all chunks are verified and whole-file source/target SHA-256 values match.
- Per-file and per-chunk state is persisted in SQLite. A chunk interrupted by process exit is retried from its start; previously verified chunks remain.
- Task rename and two delete actions: metadata-only, or metadata plus cleanup of `.partial` files associated with that task. Neither action deletes verified target files.
- AppData is the default storage location; a UI option switches to portable storage beside the executable. Switching location does not move data automatically.
- A conservative V2 importer checks the old `%LOCALAPPDATA%\SSDRescue\jobs.db`. It leaves that file untouched and imports each V2 job into a separate V3 task. A V2 file is imported as already verified only when its old saved SHA-256 matches the existing target file; otherwise it is queued again.
- GitHub Actions publishes both self-contained and framework-dependent packages.

## Important limitations of this preview

- This is a development preview and has **not yet been compiled or tested on a Windows machine**. The current authoring environment has no .NET SDK. Run the GitHub Actions workflow before using it against an unstable source disk.
- Windows storage-driver I/O can become stuck below the .NET cancellation layer. If a physical device or driver never returns from a read, the UI may be unable to stop that individual I/O immediately. Do not assume a timeout can safely cancel a kernel-level disk request.
- A scan interrupted by a directory-enumeration error must be reviewed; this preview does not yet provide a dedicated per-directory scan-error queue.
- The portable/AppData switch selects a separate catalog. It does not merge or move tasks between catalogs.
- The first preview uses a fixed 64 MiB chunk size. A later iteration can expose this as a setting after testing.

## Build

```powershell
dotnet publish src/SSDRescue/SSDRescue.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/self-contained

dotnet publish src/SSDRescue/SSDRescue.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/framework-dependent
```

The framework-dependent package requires the .NET 8 Desktop Runtime on the target computer.

## Data safety notes

The program never intentionally writes to the source. Do not enable destructive disk operations, TRIM, formatting, or repair commands on the source device while recovering data. Treat `.partial` files as potentially valuable recovery data; do not delete them manually unless you understand which task owns them.
