using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

namespace SSDRescue;

internal static class LegacyV2Importer
{
    public static void TryImport(TaskCatalog catalog,string legacyDbPath,Action<string> log)
    {
        if(!File.Exists(legacyDbPath)||catalog.GetSetting("legacy_v2_import") is not null)return;
        try
        {
            var cs=new SqliteConnectionStringBuilder{DataSource=legacyDbPath,Mode=SqliteOpenMode.ReadOnly}.ToString();
            using var c=new SqliteConnection(cs);c.Open();
            using var q=c.CreateCommand();q.CommandText="SELECT id,source,target,source_serial,created FROM jobs ORDER BY created";
            var jobs=new List<(string id,string source,string target,uint serial,string created)>();
            using(var r=q.ExecuteReader())while(r.Read())jobs.Add((r.GetString(0),r.GetString(1),r.GetString(2),r.IsDBNull(3)?0:checked((uint)r.GetInt64(3)),r.GetString(4)));
            if(jobs.Count==0){catalog.SetSetting("legacy_v2_import","empty");return;}
            foreach(var job in jobs)
            {
                string markerKey="legacy_job_"+job.id;
                string? taskId=catalog.GetSetting(markerKey);
                string label="";try{if(Directory.Exists(job.source))label=VolumeIdentity.GetVolumeLabel(job.source);}catch{}
                string baseName=string.IsNullOrWhiteSpace(label)?"旧任务":label;
                string taskName=$"{baseName}-V2旧任务";
                if(taskId is null)
                {
                    taskId=catalog.CreateTask(taskName,job.source,job.target,job.serial,label);
                    // Save the mapping before importing rows so an interrupted migration can resume idempotently.
                    catalog.SetSetting(markerKey,taskId);
                }
                string? dbPath=catalog.GetDatabasePath(taskId);if(dbPath is null)continue;
                var db=new TaskDatabase(dbPath);
                using var files=c.CreateCommand();files.CommandText="SELECT rel,length,lastwrite,status,sha256 FROM files WHERE job_id=$id ORDER BY id";files.Parameters.AddWithValue("$id",job.id);
                using var fr=files.ExecuteReader();
                while(fr.Read())
                {
                    string rel=fr.GetString(0);long length=fr.GetInt64(1);long ticks=fr.GetInt64(2);string status=fr.GetString(3);string? hash=fr.IsDBNull(4)?null:fr.GetString(4);
                    bool verified=false;
                    if(string.Equals(status,"Success",StringComparison.OrdinalIgnoreCase)&&!string.IsNullOrWhiteSpace(hash))
                    {
                        try{string target=SafePath.UnderRoot(job.target,rel);verified=File.Exists(target)&&string.Equals(Hash(target),hash,StringComparison.OrdinalIgnoreCase)&&new FileInfo(target).Length==length;}catch{}
                    }
                    db.ImportLegacyFile(rel,length,ticks,status,verified,hash);
                }
                log($"已导入 V2 任务：{taskName}（仅保留目标文件经旧 SHA-256 再验证通过的成功状态；其余文件重新进入抢救队列）。");
            }
            catalog.SetSetting("legacy_v2_import",DateTime.UtcNow.ToString("O"));
            log("V2 旧数据库保持原样未删除。迁移后请先检查任务列表；确认无误前不要手动删除旧 jobs.db。");
        }
        catch(Exception ex){log("V2 任务自动导入未完成，原 jobs.db 未修改："+ex.Message);}
    }

    private static string Hash(string path)
    {using var fs=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.SequentialScan);using var sha=SHA256.Create();return Convert.ToHexString(sha.ComputeHash(fs));}
}
