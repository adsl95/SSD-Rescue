using Microsoft.Data.Sqlite;

namespace SSDRescue;

/// <summary>
/// V3.1 keeps a small global catalog and a separate SQLite database for each task.
/// </summary>
public sealed class TaskCatalog
{
    private readonly string _connectionString;
    public string RootDirectory { get; }
    public string JobsDirectory => Path.Combine(RootDirectory, "Jobs");

    public TaskCatalog(string rootDirectory)
    {
        RootDirectory = rootDirectory;
        Directory.CreateDirectory(rootDirectory);
        Directory.CreateDirectory(JobsDirectory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(rootDirectory, "catalog.db"),
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
PRAGMA journal_mode=WAL;
CREATE TABLE IF NOT EXISTS tasks(
 id TEXT PRIMARY KEY, name TEXT NOT NULL, source TEXT NOT NULL, target TEXT NOT NULL,
 source_serial INTEGER NOT NULL, volume_label TEXT NOT NULL DEFAULT '',
 db_path TEXT NOT NULL, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
";
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open() { var c = new SqliteConnection(_connectionString); c.Open(); return c; }

    public List<RescueTask> GetTasks()
    {
        var list = new List<RescueTask>();
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,name,source,target,source_serial,volume_label,created_utc FROM tasks ORDER BY updated_utc DESC";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new RescueTask(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
            checked((uint)r.GetInt64(4)), r.GetString(5), r.GetString(6)));
        return list;
    }

    public string CreateTask(string name, string source, string target, uint serial, string volumeLabel)
    {
        string id = Guid.NewGuid().ToString("N");
        string dir = Path.Combine(JobsDirectory, id);
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, "task.db");
        var now = DateTime.UtcNow.ToString("O");
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO tasks(id,name,source,target,source_serial,volume_label,db_path,created_utc,updated_utc) VALUES($id,$n,$s,$t,$v,$l,$d,$now,$now)";
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$s", source); cmd.Parameters.AddWithValue("$t", target);
        cmd.Parameters.AddWithValue("$v", (long)serial); cmd.Parameters.AddWithValue("$l", volumeLabel);
        cmd.Parameters.AddWithValue("$d", dbPath); cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
        new TaskDatabase(dbPath);
        return id;
    }

    public string? GetDatabasePath(string id)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT db_path FROM tasks WHERE id=$id"; cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    public RescueTask? GetTask(string id) => GetTasks().FirstOrDefault(x => x.Id == id);

    public void Rename(string id, string name)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE tasks SET name=$n,updated_utc=$u WHERE id=$id";
        cmd.Parameters.AddWithValue("$n", name); cmd.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery();
    }

    public string? GetSetting(string key)
    {
        using var c=Open(); using var q=c.CreateCommand(); q.CommandText="SELECT value FROM settings WHERE key=$k"; q.Parameters.AddWithValue("$k",key);
        return q.ExecuteScalar() as string;
    }
    public void SetSetting(string key,string value)
    {
        using var c=Open(); using var q=c.CreateCommand(); q.CommandText="INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v";
        q.Parameters.AddWithValue("$k",key); q.Parameters.AddWithValue("$v",value); q.ExecuteNonQuery();
    }

    public void DeleteTaskRecord(string id)
    {
        // Deliberately remove only catalog metadata and the task database directory.
        // The target directory, verified output files and *.partial files are untouched.
        string? dbPath = GetDatabasePath(id);
        using (var c = Open()) using (var cmd = c.CreateCommand())
        { cmd.CommandText = "DELETE FROM tasks WHERE id=$id"; cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery(); }
        if (!string.IsNullOrWhiteSpace(dbPath))
        {
            string? dir = Path.GetDirectoryName(dbPath);
            string jobsRoot = Path.GetFullPath(JobsDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            bool owned = dir is not null && Path.GetFullPath(dir).StartsWith(jobsRoot, StringComparison.OrdinalIgnoreCase);
            if (owned && dir is not null && Directory.Exists(dir))
            {
                // Database sidecars and metadata only. Never traverse or delete target files.
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
                    try { File.Delete(f); } catch { }
                try { Directory.Delete(dir, false); } catch { }
            }
        }
    }
}

public sealed class TaskDatabase
{
    public const int DefaultChunkSize = 64 * 1024 * 1024;
    public const int FilePageSize = 256;
    private readonly string _cs;

    public TaskDatabase(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = @"
PRAGMA journal_mode=WAL;
PRAGMA synchronous=FULL;
PRAGMA busy_timeout=30000;
PRAGMA wal_autocheckpoint=1000;
CREATE TABLE IF NOT EXISTS files(
 id INTEGER PRIMARY KEY AUTOINCREMENT, rel TEXT NOT NULL UNIQUE, length INTEGER NOT NULL,
 lastwrite INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'Pending', sha256 TEXT,
 error TEXT, attempts INTEGER NOT NULL DEFAULT 0, finalize_attempts INTEGER NOT NULL DEFAULT 0,
 next_finalize_utc TEXT);
CREATE TABLE IF NOT EXISTS chunks(
 id INTEGER PRIMARY KEY AUTOINCREMENT, file_id INTEGER NOT NULL, offset INTEGER NOT NULL,
 length INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'Pending', attempts INTEGER NOT NULL DEFAULT 0,
 error TEXT, next_retry_utc TEXT, UNIQUE(file_id,offset), FOREIGN KEY(file_id) REFERENCES files(id));
CREATE TABLE IF NOT EXISTS attempts(
 id INTEGER PRIMARY KEY AUTOINCREMENT, file_id INTEGER NOT NULL, chunk_id INTEGER,
 started_utc TEXT NOT NULL, ended_utc TEXT, status TEXT, error TEXT);
CREATE TABLE IF NOT EXISTS metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS file_pages(page_index INTEGER PRIMARY KEY, first_id INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS scan_issues(
 id INTEGER PRIMARY KEY AUTOINCREMENT, path TEXT NOT NULL, operation TEXT NOT NULL,
 error TEXT NOT NULL, created_utc TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS idx_scan_issues_id ON scan_issues(id);
CREATE INDEX IF NOT EXISTS idx_files_status_id ON files(status,id);
CREATE INDEX IF NOT EXISTS idx_chunks_file_status_offset ON chunks(file_id,status,offset);
CREATE INDEX IF NOT EXISTS idx_chunks_status ON chunks(status);
CREATE INDEX IF NOT EXISTS idx_attempts_chunk_id_id ON attempts(chunk_id,id);
";
        cmd.ExecuteNonQuery();
        EnsureColumn(c, "chunks", "next_retry_utc", "TEXT");
        EnsureColumn(c, "files", "finalize_attempts", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(c, "files", "next_finalize_utc", "TEXT");
        using (var retryIndex = c.CreateCommand())
        {
            retryIndex.CommandText = "CREATE INDEX IF NOT EXISTS idx_chunks_retry ON chunks(status,attempts,next_retry_utc,file_id); CREATE INDEX IF NOT EXISTS idx_chunks_file_retry ON chunks(file_id,status,attempts,next_retry_utc,offset); CREATE INDEX IF NOT EXISTS idx_files_finalize ON files(status,finalize_attempts,next_finalize_utc,id);";
            retryIndex.ExecuteNonQuery();
        }
        using var recover = c.CreateCommand();
        recover.CommandText = @"UPDATE attempts SET ended_utc=COALESCE(ended_utc,$now),status=COALESCE(status,'Interrupted'),error=COALESCE(error,'程序上次退出时尝试尚未结束') WHERE ended_utc IS NULL;
UPDATE chunks SET status='Failed',error='程序上次退出时区段未完成',next_retry_utc=NULL WHERE status='Copying';";
        recover.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O")); recover.ExecuteNonQuery();
        EnsureFilePageIndex(c);
    }

    private static void EnsureFilePageIndex(SqliteConnection c)
    {
        using var q = c.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM files";
        long actual = Convert.ToInt64(q.ExecuteScalar());
        using var meta = c.CreateCommand(); meta.CommandText = "SELECT value FROM metadata WHERE key='file_count'";
        long stored = long.TryParse(meta.ExecuteScalar() as string, out var n) ? n : -1;
        using var pages = c.CreateCommand(); pages.CommandText = "SELECT COUNT(*) FROM file_pages";
        long pageCount = Convert.ToInt64(pages.ExecuteScalar());
        long expectedPages = (actual + FilePageSize - 1) / FilePageSize;
        if (stored == actual && pageCount == expectedPages) return;
        using var tx = c.BeginTransaction();
        using var rebuild = c.CreateCommand(); rebuild.Transaction = tx;
        rebuild.CommandText = "DELETE FROM file_pages; INSERT INTO file_pages(page_index,first_id) SELECT (rn-1)/256,id FROM (SELECT id,ROW_NUMBER() OVER(ORDER BY id) AS rn FROM files) WHERE (rn-1)%256=0; INSERT INTO metadata(key,value) VALUES('file_count',$n) ON CONFLICT(key) DO UPDATE SET value=$n;";
        rebuild.Parameters.AddWithValue("$n", actual.ToString()); rebuild.ExecuteNonQuery(); tx.Commit();
    }

    private static void EnsureColumn(SqliteConnection c, string table, string column, string declaration)
    {
        using var q = c.CreateCommand(); q.CommandText = $"PRAGMA table_info({table})";
        using var r = q.ExecuteReader();
        while (r.Read()) if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return;
        r.Close();
        using var alter = c.CreateCommand(); alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {declaration}"; alter.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs); c.Open();
        using var pragma=c.CreateCommand(); pragma.CommandText="PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=30000; PRAGMA wal_autocheckpoint=1000;"; pragma.ExecuteNonQuery();
        return c;
    }

    public int FileCount { get { using var c=Open(); using var q=c.CreateCommand(); q.CommandText="SELECT COUNT(*) FROM files"; return Convert.ToInt32(q.ExecuteScalar()); } }

    public bool ScanComplete
    {
        get { using var c=Open(); using var q=c.CreateCommand(); q.CommandText="SELECT value FROM metadata WHERE key='scan_complete'"; return string.Equals(q.ExecuteScalar() as string,"1",StringComparison.Ordinal); }
    }
    public void MarkScanComplete(bool complete)
    {
        using var c=Open(); using var q=c.CreateCommand(); q.CommandText="INSERT INTO metadata(key,value) VALUES('scan_complete',$v) ON CONFLICT(key) DO UPDATE SET value=$v";
        q.Parameters.AddWithValue("$v",complete?"1":"0"); q.ExecuteNonQuery();
    }

    public void BeginScan()
    {
        using var c=Open(); using var tx=c.BeginTransaction();
        using var clear=c.CreateCommand(); clear.Transaction=tx; clear.CommandText="DELETE FROM scan_issues"; clear.ExecuteNonQuery();
        using var mark=c.CreateCommand(); mark.Transaction=tx;
        mark.CommandText="INSERT INTO metadata(key,value) VALUES('scan_complete','0') ON CONFLICT(key) DO UPDATE SET value='0'";
        mark.ExecuteNonQuery(); tx.Commit();
    }

    public void RecordScanIssue(string path, string operation, string error)
    {
        using var c=Open(); using var q=c.CreateCommand();
        q.CommandText="INSERT INTO scan_issues(path,operation,error,created_utc) VALUES($p,$o,$e,$u)";
        q.Parameters.AddWithValue("$p",path); q.Parameters.AddWithValue("$o",operation);
        q.Parameters.AddWithValue("$e",error); q.Parameters.AddWithValue("$u",DateTime.UtcNow.ToString("O"));
        q.ExecuteNonQuery();
    }

    public long ScanIssueCount
    {
        get { using var c=Open(); using var q=c.CreateCommand(); q.CommandText="SELECT COUNT(*) FROM scan_issues"; return Convert.ToInt64(q.ExecuteScalar()); }
    }

    public void AddFilesBatch(IReadOnlyList<(string Relative, long Length, long Ticks)> files)
    {
        if (files.Count == 0) return;
        using var c = Open(); using var tx = c.BeginTransaction();
        long fileCount;
        using (var getCount = c.CreateCommand())
        {
            getCount.Transaction = tx; getCount.CommandText = "SELECT value FROM metadata WHERE key='file_count'";
            string? stored = getCount.ExecuteScalar() as string;
            fileCount = long.TryParse(stored, out var n) ? n : Convert.ToInt64(Scalar(c, tx, "SELECT COUNT(*) FROM files"));
        }
        using var insertFile = c.CreateCommand(); insertFile.Transaction = tx;
        insertFile.CommandText = "INSERT OR IGNORE INTO files(rel,length,lastwrite) VALUES($r,$l,$t)";
        var pr = insertFile.Parameters.Add("$r", SqliteType.Text); var pl = insertFile.Parameters.Add("$l", SqliteType.Integer); var pt = insertFile.Parameters.Add("$t", SqliteType.Integer);
        using var find = c.CreateCommand(); find.Transaction = tx; find.CommandText = "SELECT id,length,lastwrite FROM files WHERE rel=$r";
        var fr = find.Parameters.Add("$r", SqliteType.Text);
        using var update = c.CreateCommand(); update.Transaction = tx; update.CommandText = "UPDATE files SET length=$l,lastwrite=$t,status='Pending',sha256=NULL,error=NULL,attempts=0,finalize_attempts=0,next_finalize_utc=NULL WHERE id=$id";
        var ul = update.Parameters.Add("$l", SqliteType.Integer); var ut = update.Parameters.Add("$t", SqliteType.Integer); var uid = update.Parameters.Add("$id", SqliteType.Integer);
        using var deleteAttempts = c.CreateCommand(); deleteAttempts.Transaction = tx; deleteAttempts.CommandText = "DELETE FROM attempts WHERE file_id=$id"; var daid = deleteAttempts.Parameters.Add("$id", SqliteType.Integer);
        using var deleteChunks = c.CreateCommand(); deleteChunks.Transaction = tx; deleteChunks.CommandText = "DELETE FROM chunks WHERE file_id=$id"; var did = deleteChunks.Parameters.Add("$id", SqliteType.Integer);
        using var insertChunk = c.CreateCommand(); insertChunk.Transaction = tx;
        insertChunk.CommandText = "INSERT OR IGNORE INTO chunks(file_id,offset,length) VALUES($id,$offset,$length)";
        var ci = insertChunk.Parameters.Add("$id", SqliteType.Integer); var co = insertChunk.Parameters.Add("$offset", SqliteType.Integer); var cl = insertChunk.Parameters.Add("$length", SqliteType.Integer);
        using var insertPage = c.CreateCommand(); insertPage.Transaction = tx;
        insertPage.CommandText = "INSERT OR IGNORE INTO file_pages(page_index,first_id) VALUES($page,$id)";
        var pp = insertPage.Parameters.Add("$page", SqliteType.Integer); var pi = insertPage.Parameters.Add("$id", SqliteType.Integer);

        foreach (var f in files)
        {
            pr.Value = f.Relative; pl.Value = f.Length; pt.Value = f.Ticks;
            int inserted = insertFile.ExecuteNonQuery();
            fr.Value = f.Relative; long id; long oldLength; long oldTicks;
            using (var r = find.ExecuteReader()) { if (!r.Read()) throw new InvalidOperationException("批量扫描后无法读取文件记录 ID"); id = r.GetInt64(0); oldLength = r.GetInt64(1); oldTicks = r.GetInt64(2); }
            if (inserted > 0)
            {
                fileCount++;
                if ((fileCount - 1) % FilePageSize == 0) { pp.Value = (fileCount - 1) / FilePageSize; pi.Value = id; insertPage.ExecuteNonQuery(); }
            }
            if (oldLength != f.Length || oldTicks != f.Ticks)
            {
                uid.Value = id; ul.Value = f.Length; ut.Value = f.Ticks; update.ExecuteNonQuery();
                daid.Value = id; deleteAttempts.ExecuteNonQuery(); did.Value = id; deleteChunks.ExecuteNonQuery();
            }
            ci.Value = id;
            for (long offset = 0; offset < f.Length; offset += DefaultChunkSize)
            {
                co.Value = offset; cl.Value = (int)Math.Min(DefaultChunkSize, f.Length - offset); insertChunk.ExecuteNonQuery();
            }
        }
        using (var saveCount = c.CreateCommand())
        {
            saveCount.Transaction = tx;
            saveCount.CommandText = "INSERT INTO metadata(key,value) VALUES('file_count',$n) ON CONFLICT(key) DO UPDATE SET value=$n";
            saveCount.Parameters.AddWithValue("$n", fileCount.ToString()); saveCount.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static object Scalar(SqliteConnection c, SqliteTransaction tx, string sql)
    {
        using var q = c.CreateCommand(); q.Transaction = tx; q.CommandText = sql;
        return q.ExecuteScalar() ?? 0L;
    }

    public List<RescueFile> GetFilesPage(int pageIndex, int limit)
    {
        var a = new List<RescueFile>(limit);
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = @"SELECT id,rel,length,lastwrite,status,sha256 FROM files
WHERE id >= COALESCE((SELECT first_id FROM file_pages WHERE page_index=$page),9223372036854775807)
ORDER BY id LIMIT $limit";
        q.Parameters.AddWithValue("$page", pageIndex); q.Parameters.AddWithValue("$limit", limit);
        using var r = q.ExecuteReader();
        while (r.Read()) a.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        return a;
    }

    public List<RescueFile> GetPendingFilesAfter(long lastId, int limit, int maxAttempts, DateTime nowUtc)
    {
        var a = new List<RescueFile>(limit);
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = @"SELECT f.id,f.rel,f.length,f.lastwrite,f.status,f.sha256 FROM files f
WHERE f.id>$id AND f.status NOT IN ('Verified','SourceChanged','RetryExhausted')
AND f.finalize_attempts<$max AND (f.next_finalize_utc IS NULL OR f.next_finalize_utc<=$now)
AND (NOT EXISTS(SELECT 1 FROM chunks z WHERE z.file_id=f.id)
 OR NOT EXISTS(SELECT 1 FROM chunks z WHERE z.file_id=f.id AND z.status<>'Verified')
 OR EXISTS(SELECT 1 FROM chunks ch WHERE ch.file_id=f.id AND ch.status NOT IN ('Verified','RetryExhausted')
 AND ch.attempts<$max AND (ch.next_retry_utc IS NULL OR ch.next_retry_utc<=$now)))
ORDER BY f.id LIMIT $limit";
        q.Parameters.AddWithValue("$id", lastId); q.Parameters.AddWithValue("$limit", limit);
        q.Parameters.AddWithValue("$max", maxAttempts); q.Parameters.AddWithValue("$now", nowUtc.ToString("O"));
        using var r = q.ExecuteReader();
        while (r.Read()) a.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        return a;
    }

    public List<RescueChunk> GetAllChunks(long fileId)
    {
        var a=new List<RescueChunk>(); using var c=Open(); using var q=c.CreateCommand();
        q.CommandText="SELECT id,file_id,offset,length,status,attempts FROM chunks WHERE file_id=$f ORDER BY offset";
        q.Parameters.AddWithValue("$f",fileId); using var r=q.ExecuteReader();
        while(r.Read()) a.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),r.GetString(4),r.GetInt32(5)));
        return a;
    }

    public List<RescueChunk> GetPendingChunks(long fileId, int maxAttempts, DateTime nowUtc)
    {
        var a = new List<RescueChunk>(); using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = @"SELECT id,file_id,offset,length,status,attempts FROM chunks
WHERE file_id=$f AND status NOT IN ('Verified','RetryExhausted') AND attempts<$max
AND (next_retry_utc IS NULL OR next_retry_utc<=$now) ORDER BY offset";
        q.Parameters.AddWithValue("$f", fileId); q.Parameters.AddWithValue("$max", maxAttempts); q.Parameters.AddWithValue("$now", nowUtc.ToString("O"));
        using var r = q.ExecuteReader();
        while (r.Read()) a.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt32(3), r.GetString(4), r.GetInt32(5)));
        return a;
    }

    public void FinishChunk(long fileId, long chunkId, string status, string? error, DateTime startedUtc)
    {
        using var c = Open(); using var tx = c.BeginTransaction();
        int previousAttempts;
        using (var get = c.CreateCommand())
        {
            get.Transaction = tx; get.CommandText = "SELECT attempts FROM chunks WHERE id=$id";
            get.Parameters.AddWithValue("$id", chunkId);
            previousAttempts = Convert.ToInt32(get.ExecuteScalar() ?? throw new InvalidOperationException("区段记录不存在"));
        }
        int newAttempts = checked(previousAttempts + 1);
        int delay = string.Equals(status, "Failed", StringComparison.Ordinal) ? Math.Min(60, 5 * (1 << Math.Min(4, Math.Max(0, newAttempts - 1)))) : 0;
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = @"UPDATE chunks SET status=$s,attempts=$a,error=$e,next_retry_utc=$retry WHERE id=$id AND file_id=$file";
            q.Parameters.AddWithValue("$s", status); q.Parameters.AddWithValue("$a", newAttempts);
            q.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value);
            q.Parameters.AddWithValue("$retry", delay == 0 ? (object)DBNull.Value : DateTime.UtcNow.AddSeconds(delay).ToString("O"));
            q.Parameters.AddWithValue("$id", chunkId); q.Parameters.AddWithValue("$file", fileId);
            if (q.ExecuteNonQuery() != 1) throw new InvalidOperationException("更新区段状态失败：记录不存在");
        }
        if (string.Equals(status, "Failed", StringComparison.Ordinal))
        {
            using var a = c.CreateCommand(); a.Transaction = tx;
            a.CommandText = "INSERT INTO attempts(file_id,chunk_id,started_utc,ended_utc,status,error) VALUES($f,$ch,$start,$end,'Failed',$e)";
            a.Parameters.AddWithValue("$f", fileId); a.Parameters.AddWithValue("$ch", chunkId);
            a.Parameters.AddWithValue("$start", startedUtc.ToString("O")); a.Parameters.AddWithValue("$end", DateTime.UtcNow.ToString("O"));
            a.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value); a.ExecuteNonQuery();
        }
        tx.Commit();
    }


    public bool AllChunksVerified(long fileId)
    { using var c=Open();using var q=c.CreateCommand();q.CommandText="SELECT COUNT(*) FROM chunks WHERE file_id=$f AND status<>'Verified'";q.Parameters.AddWithValue("$f",fileId);return Convert.ToInt32(q.ExecuteScalar())==0; }

    public void MarkFile(long id,string status,string? hash,string? error=null)
    { using var c=Open();using var q=c.CreateCommand();q.CommandText="UPDATE files SET status=$s,sha256=$h,error=$e WHERE id=$id";q.Parameters.AddWithValue("$s",status);q.Parameters.AddWithValue("$h",(object?)hash??DBNull.Value);q.Parameters.AddWithValue("$e",(object?)error??DBNull.Value);q.Parameters.AddWithValue("$id",id);q.ExecuteNonQuery(); }

    public void MarkBadChunk(long id, string error)
    {
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE chunks SET status='Failed',error=$e,next_retry_utc=$n WHERE id=$id";
        q.Parameters.AddWithValue("$e", error); q.Parameters.AddWithValue("$n", DateTime.UtcNow.AddSeconds(5).ToString("O")); q.Parameters.AddWithValue("$id", id); q.ExecuteNonQuery();
    }

    public TaskCounters GetCounters()
    {
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = @"SELECT
 (SELECT COUNT(*) FROM files),
 (SELECT COUNT(*) FROM files WHERE status='Verified'),
 (SELECT COUNT(*) FROM files WHERE status NOT IN ('Verified','SourceChanged')),
 (SELECT COUNT(*) FROM files WHERE status IN ('Failed','VerifyFailed','SegmentFailed','RetryExhausted')),
 (SELECT COUNT(*) FROM chunks),
 (SELECT COUNT(*) FROM chunks WHERE status='Verified'),
 (SELECT COUNT(*) FROM chunks WHERE status='Failed'),
 (SELECT COUNT(*) FROM chunks WHERE status='RetryExhausted'),
 (SELECT COUNT(*) FROM files WHERE status='RetryExhausted')";
        using var r = q.ExecuteReader(); r.Read();
        return new TaskCounters(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8));
    }

    public int GetRetryLimit()
    {
        using var c = Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT value FROM metadata WHERE key='max_chunk_attempts'";
        string? value = q.ExecuteScalar() as string;
        return int.TryParse(value, out int n) && n is 50 or 100 or 200 or 500 ? n : 100;
    }

    public void SetRetryLimit(int value)
    {
        if (value is not (50 or 100 or 200 or 500)) throw new ArgumentOutOfRangeException(nameof(value));
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO metadata(key,value) VALUES('max_chunk_attempts',$v) ON CONFLICT(key) DO UPDATE SET value=$v";
        q.Parameters.AddWithValue("$v", value.ToString()); q.ExecuteNonQuery();
    }

    public RetryState GetRetryState(int maxAttempts)
    {
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = @"SELECT
 ((SELECT COUNT(*) FROM chunks ch JOIN files f ON f.id=ch.file_id WHERE f.status NOT IN ('Verified','SourceChanged','RetryExhausted') AND ch.status NOT IN ('Verified','RetryExhausted') AND ch.attempts<$max AND f.finalize_attempts<$max)
  + (SELECT COUNT(*) FROM files f WHERE f.status NOT IN ('Verified','SourceChanged','RetryExhausted') AND (NOT EXISTS(SELECT 1 FROM chunks z WHERE z.file_id=f.id) OR NOT EXISTS(SELECT 1 FROM chunks z WHERE z.file_id=f.id AND z.status<>'Verified')) AND f.finalize_attempts<$max)),
 ((SELECT COUNT(*) FROM chunks ch JOIN files f ON f.id=ch.file_id WHERE f.status NOT IN ('Verified','SourceChanged','RetryExhausted') AND ch.status NOT IN ('Verified','RetryExhausted') AND ch.attempts<$max AND f.finalize_attempts<$max AND (f.next_finalize_utc IS NULL OR f.next_finalize_utc<=$now) AND (ch.next_retry_utc IS NULL OR ch.next_retry_utc<=$now))
  + (SELECT COUNT(*) FROM files f WHERE f.status NOT IN ('Verified','SourceChanged','RetryExhausted') AND (NOT EXISTS(SELECT 1 FROM chunks z WHERE z.file_id=f.id) OR NOT EXISTS(SELECT 1 FROM chunks z WHERE z.file_id=f.id AND z.status<>'Verified')) AND f.finalize_attempts<$max AND (f.next_finalize_utc IS NULL OR f.next_finalize_utc<=$now))),
 (SELECT COUNT(*) FROM chunks WHERE status='RetryExhausted'),
 (SELECT MIN(retry_time) FROM (
  SELECT CASE WHEN f.next_finalize_utc IS NULL THEN ch.next_retry_utc WHEN ch.next_retry_utc IS NULL THEN f.next_finalize_utc WHEN f.next_finalize_utc>ch.next_retry_utc THEN f.next_finalize_utc ELSE ch.next_retry_utc END AS retry_time
  FROM chunks ch JOIN files f ON f.id=ch.file_id WHERE f.status NOT IN ('Verified','SourceChanged','RetryExhausted') AND f.finalize_attempts<$max AND ch.status NOT IN ('Verified','RetryExhausted') AND ch.attempts<$max
  UNION ALL SELECT next_finalize_utc AS retry_time FROM files WHERE status NOT IN ('Verified','SourceChanged','RetryExhausted') AND finalize_attempts<$max AND next_finalize_utc IS NOT NULL))";
        q.Parameters.AddWithValue("$max", maxAttempts); q.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        using var r = q.ExecuteReader(); r.Read();
        DateTime? next = null;
        if (!r.IsDBNull(3) && DateTime.TryParse(r.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)) next = parsed.ToUniversalTime();
        return new RetryState(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), next);
    }

    public void RecordFileLevelFailure(long fileId, string error)
    {
        using var c = Open(); using var tx = c.BeginTransaction();
        int attempts;
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx; q.CommandText = "SELECT finalize_attempts FROM files WHERE id=$id";
            q.Parameters.AddWithValue("$id", fileId);
            attempts = checked(Convert.ToInt32(q.ExecuteScalar() ?? 0) + 1);
        }
        int delay = Math.Min(60, 5 * (1 << Math.Min(4, Math.Max(0, attempts - 1))));
        using (var u = c.CreateCommand())
        {
            u.Transaction = tx;
            u.CommandText = "UPDATE files SET finalize_attempts=$a,status='Failed',error=$e,next_finalize_utc=$n WHERE id=$id";
            u.Parameters.AddWithValue("$a", attempts); u.Parameters.AddWithValue("$e", error);
            u.Parameters.AddWithValue("$n", DateTime.UtcNow.AddSeconds(delay).ToString("O")); u.Parameters.AddWithValue("$id", fileId);
            if (u.ExecuteNonQuery() != 1) throw new InvalidOperationException("记录文件级失败次数时找不到文件记录");
        }
        tx.Commit();
    }

    public void CompleteFileVerification(long fileId, string hash)
    {
        using var c = Open(); using var tx = c.BeginTransaction();
        using var u = c.CreateCommand(); u.Transaction = tx;
        u.CommandText = "UPDATE files SET status='Verified',sha256=$h,error=NULL,next_finalize_utc=NULL WHERE id=$id";
        u.Parameters.AddWithValue("$h", hash); u.Parameters.AddWithValue("$id", fileId);
        if (u.ExecuteNonQuery() != 1) throw new InvalidOperationException("提交文件验证状态失败：记录不存在");
        tx.Commit();
    }

    public long CountFilesPendingFinalization(int maxAttempts)
    {
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = @"SELECT COUNT(*) FROM files f WHERE f.status NOT IN ('Verified','SourceChanged','RetryExhausted')
AND (NOT EXISTS(SELECT 1 FROM chunks z WHERE z.file_id=f.id) OR NOT EXISTS(SELECT 1 FROM chunks z WHERE z.file_id=f.id AND z.status<>'Verified'))
AND f.finalize_attempts<$max";
        q.Parameters.AddWithValue("$max", maxAttempts); return Convert.ToInt64(q.ExecuteScalar());
    }

    public void MarkAllChunksFailed(long fileId, string error)
    {
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE chunks SET status='Failed',error=$e,next_retry_utc=$n WHERE file_id=$f AND status='Verified'";
        q.Parameters.AddWithValue("$e", error); q.Parameters.AddWithValue("$n", DateTime.UtcNow.AddSeconds(5).ToString("O")); q.Parameters.AddWithValue("$f", fileId); q.ExecuteNonQuery();
    }

    public long CountUnverifiedChunks()
    {
        using var c = Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT COUNT(*) FROM chunks ch JOIN files f ON f.id=ch.file_id WHERE ch.status<>'Verified' AND f.status<>'SourceChanged'";
        return Convert.ToInt64(q.ExecuteScalar());
    }

    public void MarkExhaustedChunks(int maxAttempts)
    {
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE chunks SET status='RetryExhausted',next_retry_utc=NULL,error=COALESCE(error,'已达到单区段最大尝试次数') WHERE status NOT IN ('Verified','RetryExhausted') AND attempts >= $max";
        q.Parameters.AddWithValue("$max", maxAttempts); q.ExecuteNonQuery();
    }

    public void MarkExhaustedFiles(int maxAttempts)
    {
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = @"UPDATE files SET status='RetryExhausted',error='文件级或区段级尝试次数达到上限'
WHERE status NOT IN ('Verified','SourceChanged') AND
(finalize_attempts >= $max OR (EXISTS(SELECT 1 FROM chunks c WHERE c.file_id=files.id AND c.status='RetryExhausted')
 AND NOT EXISTS(SELECT 1 FROM chunks c WHERE c.file_id=files.id AND c.status NOT IN ('Verified','RetryExhausted')))
 )";
        q.Parameters.AddWithValue("$max", maxAttempts); q.ExecuteNonQuery();
    }

    public long CountRetryExhaustedFiles()
    {
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM files WHERE status='RetryExhausted'";
        return Convert.ToInt64(q.ExecuteScalar());
    }

    public long ResetExhaustedChunks()
    {
        using var c = Open(); using var tx = c.BeginTransaction();
        using var q = c.CreateCommand(); q.Transaction = tx;
        q.CommandText = "UPDATE chunks SET status='Pending',attempts=0,error=NULL,next_retry_utc=NULL WHERE status='RetryExhausted'";
        long changed = q.ExecuteNonQuery();
        using var f = c.CreateCommand(); f.Transaction = tx;
        f.CommandText = "UPDATE files SET status='Pending',error=NULL,finalize_attempts=0,next_finalize_utc=NULL WHERE status='RetryExhausted'";
        changed += f.ExecuteNonQuery();
        tx.Commit(); return changed;
    }

    public void Checkpoint(bool truncate = false)
    {
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = truncate ? "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA optimize;" : "PRAGMA wal_checkpoint(PASSIVE); PRAGMA optimize;";
        q.ExecuteNonQuery();
    }

    public string IntegrityCheck()
    {
        using var c = Open(); using var q = c.CreateCommand(); q.CommandText = "PRAGMA integrity_check";
        return Convert.ToString(q.ExecuteScalar()) ?? "unknown";
    }
}
