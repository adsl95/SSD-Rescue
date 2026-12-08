using Microsoft.Data.Sqlite;

namespace SSDRescue;

/// <summary>
/// V3 keeps a small global catalog and a separate SQLite database for each task.
/// The V2 jobs.db is never overwritten or deleted; see LegacyV2Importer.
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
    private readonly string _cs;

    public TaskDatabase(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = @"
PRAGMA journal_mode=WAL;
PRAGMA synchronous=FULL;
PRAGMA busy_timeout=10000;
PRAGMA wal_autocheckpoint=1000;
CREATE TABLE IF NOT EXISTS files(
 id INTEGER PRIMARY KEY AUTOINCREMENT, rel TEXT NOT NULL UNIQUE, length INTEGER NOT NULL,
 lastwrite INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'Pending', sha256 TEXT,
 error TEXT, attempts INTEGER NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS chunks(
 id INTEGER PRIMARY KEY AUTOINCREMENT, file_id INTEGER NOT NULL, offset INTEGER NOT NULL,
 length INTEGER NOT NULL, status TEXT NOT NULL DEFAULT 'Pending', attempts INTEGER NOT NULL DEFAULT 0,
 error TEXT, UNIQUE(file_id,offset), FOREIGN KEY(file_id) REFERENCES files(id));
CREATE TABLE IF NOT EXISTS attempts(
 id INTEGER PRIMARY KEY AUTOINCREMENT, file_id INTEGER NOT NULL, chunk_id INTEGER,
 started_utc TEXT NOT NULL, ended_utc TEXT, status TEXT, error TEXT);
CREATE TABLE IF NOT EXISTS metadata(key TEXT PRIMARY KEY,value TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS idx_files_status_id ON files(status,id);
CREATE INDEX IF NOT EXISTS idx_chunks_file_status_offset ON chunks(file_id,status,offset);
CREATE INDEX IF NOT EXISTS idx_chunks_status ON chunks(status);
CREATE INDEX IF NOT EXISTS idx_attempts_chunk_id_id ON attempts(chunk_id,id);
";
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_cs); c.Open();
        using var pragma=c.CreateCommand(); pragma.CommandText="PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=10000; PRAGMA wal_autocheckpoint=1000;"; pragma.ExecuteNonQuery();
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

    public void AddFilesBatch(IReadOnlyList<(string Relative, long Length, long Ticks)> files)
    {
        if (files.Count == 0) return;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var insertFile = c.CreateCommand();
        insertFile.Transaction = tx;
        insertFile.CommandText = "INSERT OR IGNORE INTO files(rel,length,lastwrite) VALUES($r,$l,$t)";
        var pr = insertFile.Parameters.Add("$r", SqliteType.Text);
        var pl = insertFile.Parameters.Add("$l", SqliteType.Integer);
        var pt = insertFile.Parameters.Add("$t", SqliteType.Integer);

        using var getId = c.CreateCommand();
        getId.Transaction = tx;
        getId.CommandText = "SELECT id FROM files WHERE rel=$r";
        var gr = getId.Parameters.Add("$r", SqliteType.Text);

        using var insertChunk = c.CreateCommand();
        insertChunk.Transaction = tx;
        insertChunk.CommandText = "INSERT OR IGNORE INTO chunks(file_id,offset,length) VALUES($id,$offset,$length)";
        var ci = insertChunk.Parameters.Add("$id", SqliteType.Integer);
        var co = insertChunk.Parameters.Add("$offset", SqliteType.Integer);
        var cl = insertChunk.Parameters.Add("$length", SqliteType.Integer);

        foreach (var f in files)
        {
            pr.Value = f.Relative; pl.Value = f.Length; pt.Value = f.Ticks;
            insertFile.ExecuteNonQuery();
            gr.Value = f.Relative;
            long id = Convert.ToInt64(getId.ExecuteScalar());
            for (long offset = 0; offset < f.Length; offset += DefaultChunkSize)
            {
                ci.Value = id; co.Value = offset;
                cl.Value = (int)Math.Min(DefaultChunkSize, f.Length - offset);
                insertChunk.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    public List<RescueFile> GetFilesPage(int offset, int limit)
    {
        var a = new List<RescueFile>(limit);
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id,rel,length,lastwrite,status,sha256 FROM files ORDER BY id LIMIT $limit OFFSET $offset";
        q.Parameters.AddWithValue("$limit", limit); q.Parameters.AddWithValue("$offset", offset);
        using var r = q.ExecuteReader();
        while (r.Read()) a.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        return a;
    }

    public List<RescueFile> GetPendingFilesAfter(long lastId, int limit)
    {
        var a = new List<RescueFile>(limit);
        using var c = Open(); using var q = c.CreateCommand();
        q.CommandText = @"SELECT id,rel,length,lastwrite,status,sha256 FROM files
WHERE id>$id AND status NOT IN ('Verified','SourceChanged') ORDER BY id LIMIT $limit";
        q.Parameters.AddWithValue("$id", lastId); q.Parameters.AddWithValue("$limit", limit);
        using var r = q.ExecuteReader();
        while (r.Read()) a.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
        return a;
    }

    public void AddFile(string relative, long length, long ticks)
    {
        using var c=Open(); using var tx=c.BeginTransaction();
        using var q=c.CreateCommand(); q.Transaction=tx;
        q.CommandText="INSERT OR IGNORE INTO files(rel,length,lastwrite) VALUES($r,$l,$t)";
        q.Parameters.AddWithValue("$r",relative); q.Parameters.AddWithValue("$l",length); q.Parameters.AddWithValue("$t",ticks);
        q.ExecuteNonQuery();
        using var find=c.CreateCommand(); find.Transaction=tx; find.CommandText="SELECT id FROM files WHERE rel=$r"; find.Parameters.AddWithValue("$r",relative);
        long id=Convert.ToInt64(find.ExecuteScalar());
        using var check=c.CreateCommand(); check.Transaction=tx; check.CommandText="SELECT COUNT(*) FROM chunks WHERE file_id=$id"; check.Parameters.AddWithValue("$id",id);
        if(Convert.ToInt32(check.ExecuteScalar())==0)
        {
            long offset=0;
            do
            {
                int len=(int)Math.Min(DefaultChunkSize, Math.Max(0,length-offset));
                using var ins=c.CreateCommand(); ins.Transaction=tx;
                ins.CommandText="INSERT OR IGNORE INTO chunks(file_id,offset,length) VALUES($id,$o,$l)";
                ins.Parameters.AddWithValue("$id",id); ins.Parameters.AddWithValue("$o",offset); ins.Parameters.AddWithValue("$l",len); ins.ExecuteNonQuery();
                offset+=len;
            } while(offset<length);
        }
        tx.Commit();
    }

    public void ImportLegacyFile(string relative,long length,long ticks,string? legacyStatus,bool targetVerified,string? hash)
    {
        AddFile(relative,length,ticks);
        using var c=Open(); using var tx=c.BeginTransaction();
        using var find=c.CreateCommand(); find.Transaction=tx; find.CommandText="SELECT id FROM files WHERE rel=$r"; find.Parameters.AddWithValue("$r",relative);
        long id=Convert.ToInt64(find.ExecuteScalar());
        if(targetVerified && string.Equals(legacyStatus,"Success",StringComparison.OrdinalIgnoreCase))
        {
            using var chunks=c.CreateCommand(); chunks.Transaction=tx; chunks.CommandText="UPDATE chunks SET status='Verified' WHERE file_id=$f"; chunks.Parameters.AddWithValue("$f",id); chunks.ExecuteNonQuery();
            using var file=c.CreateCommand(); file.Transaction=tx; file.CommandText="UPDATE files SET status='Verified',sha256=$h WHERE id=$f"; file.Parameters.AddWithValue("$h",(object?)hash??DBNull.Value); file.Parameters.AddWithValue("$f",id); file.ExecuteNonQuery();
        }
        else if(string.Equals(legacyStatus,"SourceChanged",StringComparison.OrdinalIgnoreCase))
        {
            using var file=c.CreateCommand(); file.Transaction=tx; file.CommandText="UPDATE files SET status='SourceChanged' WHERE id=$f"; file.Parameters.AddWithValue("$f",id); file.ExecuteNonQuery();
        }
        else
        {
            using var chunks=c.CreateCommand(); chunks.Transaction=tx; chunks.CommandText="UPDATE chunks SET status='Pending',error=NULL WHERE file_id=$f"; chunks.Parameters.AddWithValue("$f",id); chunks.ExecuteNonQuery();
            using var file=c.CreateCommand(); file.Transaction=tx; file.CommandText="UPDATE files SET status='Pending',sha256=NULL WHERE id=$f"; file.Parameters.AddWithValue("$f",id); file.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<RescueFile> GetFiles()
    {
        var a=new List<RescueFile>(); using var c=Open(); using var q=c.CreateCommand();
        q.CommandText="SELECT id,rel,length,lastwrite,status,sha256 FROM files ORDER BY id";
        using var r=q.ExecuteReader(); while(r.Read()) a.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetString(4),r.IsDBNull(5)?null:r.GetString(5)));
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

    public List<RescueChunk> GetPendingChunks(long fileId)
    {
        var a=new List<RescueChunk>(); using var c=Open(); using var q=c.CreateCommand();
        q.CommandText="SELECT id,file_id,offset,length,status,attempts FROM chunks WHERE file_id=$f AND status<>'Verified' ORDER BY CASE status WHEN 'Pending' THEN 0 ELSE 1 END,offset";
        q.Parameters.AddWithValue("$f",fileId); using var r=q.ExecuteReader();
        while(r.Read()) a.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),r.GetString(4),r.GetInt32(5)));
        return a;
    }

    public void StartAttempt(long fileId,long chunkId)
    {
        using var c=Open(); using var tx=c.BeginTransaction();
        using(var u=c.CreateCommand()){u.Transaction=tx;u.CommandText="UPDATE chunks SET status='Copying',attempts=attempts+1,error=NULL WHERE id=$id";u.Parameters.AddWithValue("$id",chunkId);u.ExecuteNonQuery();}
        using(var u=c.CreateCommand()){u.Transaction=tx;u.CommandText="UPDATE files SET status='Copying',attempts=attempts+1 WHERE id=$id";u.Parameters.AddWithValue("$id",fileId);u.ExecuteNonQuery();}
        using(var i=c.CreateCommand()){i.Transaction=tx;i.CommandText="INSERT INTO attempts(file_id,chunk_id,started_utc) VALUES($f,$ch,$n)";i.Parameters.AddWithValue("$f",fileId);i.Parameters.AddWithValue("$ch",chunkId);i.Parameters.AddWithValue("$n",DateTime.UtcNow.ToString("O"));i.ExecuteNonQuery();}
        tx.Commit();
    }

    public void FinishChunk(long chunkId,string status,string? error)
    {
        using var c=Open(); using var tx=c.BeginTransaction();
        using(var q=c.CreateCommand())
        {
            q.Transaction=tx;
            q.CommandText="UPDATE chunks SET status=$s,error=$e WHERE id=$id";
            q.Parameters.AddWithValue("$s",status); q.Parameters.AddWithValue("$e",(object?)error??DBNull.Value); q.Parameters.AddWithValue("$id",chunkId);
            q.ExecuteNonQuery();
        }
        using(var u=c.CreateCommand())
        {
            u.Transaction=tx;
            u.CommandText="UPDATE attempts SET ended_utc=$n,status=$s,error=$e WHERE id=(SELECT MAX(id) FROM attempts WHERE chunk_id=$id)";
            u.Parameters.AddWithValue("$n",DateTime.UtcNow.ToString("O")); u.Parameters.AddWithValue("$s",status);
            u.Parameters.AddWithValue("$e",(object?)error??DBNull.Value); u.Parameters.AddWithValue("$id",chunkId);
            u.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public bool AllChunksVerified(long fileId)
    { using var c=Open();using var q=c.CreateCommand();q.CommandText="SELECT COUNT(*) FROM chunks WHERE file_id=$f AND status<>'Verified'";q.Parameters.AddWithValue("$f",fileId);return Convert.ToInt32(q.ExecuteScalar())==0; }

    public void MarkFile(long id,string status,string? hash,string? error=null)
    { using var c=Open();using var q=c.CreateCommand();q.CommandText="UPDATE files SET status=$s,sha256=$h,error=$e WHERE id=$id";q.Parameters.AddWithValue("$s",status);q.Parameters.AddWithValue("$h",(object?)hash??DBNull.Value);q.Parameters.AddWithValue("$e",(object?)error??DBNull.Value);q.Parameters.AddWithValue("$id",id);q.ExecuteNonQuery(); }

    public void MarkBadChunk(long id,string error)
    { using var c=Open();using var q=c.CreateCommand();q.CommandText="UPDATE chunks SET status='Failed',error=$e WHERE id=$id";q.Parameters.AddWithValue("$e",error);q.Parameters.AddWithValue("$id",id);q.ExecuteNonQuery(); }

    public TaskCounters GetCounters()
    {
        using var c=Open(); using var q=c.CreateCommand();
        q.CommandText = @"SELECT
 (SELECT COUNT(*) FROM files),
 (SELECT COUNT(*) FROM files WHERE status='Verified'),
 (SELECT COUNT(*) FROM files WHERE status NOT IN ('Verified','SourceChanged')),
 (SELECT COUNT(*) FROM files WHERE status IN ('Failed','VerifyFailed','SegmentFailed')),
 (SELECT COUNT(*) FROM chunks),
 (SELECT COUNT(*) FROM chunks WHERE status='Verified'),
 (SELECT COUNT(*) FROM chunks WHERE status='Failed')";
        using var r=q.ExecuteReader(); r.Read();
        return new TaskCounters(r.GetInt32(0),r.GetInt32(1),r.GetInt32(2),r.GetInt32(3),r.GetInt32(4),r.GetInt32(5),r.GetInt32(6));
    }

    public void ResetFailedChunks(long fileId)
    { using var c=Open();using var q=c.CreateCommand();q.CommandText="UPDATE chunks SET status='Pending',error=NULL WHERE file_id=$f AND status='Failed'";q.Parameters.AddWithValue("$f",fileId);q.ExecuteNonQuery(); }
}
