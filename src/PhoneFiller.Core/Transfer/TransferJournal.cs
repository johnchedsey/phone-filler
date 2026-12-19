using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Storage;

namespace PhoneFiller.Core.Transfer;

public enum JobStatus { Pending = 0, Running = 1, Interrupted = 2, Completed = 3 }
public enum ItemStatus { Pending = 0, Done = 1, Failed = 2 }

public sealed record TransferJob(long Id, string DeviceId, string TargetRoot, DateTime Created, JobStatus Status,
    bool ClearTargetPending, int Seed, int TotalItems, int DoneItems, long TotalBytes, long DoneBytes)
{
    public bool IsUnfinished => Status != JobStatus.Completed;
}

public sealed record JobItem(long Id, long JobId, int Seq, string LocalPath, string RemotePath, long Size, ItemStatus Status, string? Error);

/// <summary>
/// Persists every transfer job and its file list in SQLite before the first byte is sent,
/// so a crash, a pulled cable or a closed app can always be resumed.
/// </summary>
public sealed class TransferJournal(Database db)
{
    public long CreateJob(string deviceId, string targetRoot, bool clearTarget, int seed, IEnumerable<PlannedItem> items)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        long jobId;
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO jobs(device_id, target_root, created, status, clear_target_pending, seed)
                VALUES($d, $t, $c, $s, $clr, $seed); SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$d", deviceId);
            cmd.Parameters.AddWithValue("$t", targetRoot);
            cmd.Parameters.AddWithValue("$c", DateTime.UtcNow.Ticks);
            cmd.Parameters.AddWithValue("$s", (int)JobStatus.Pending);
            cmd.Parameters.AddWithValue("$clr", clearTarget ? 1 : 0);
            cmd.Parameters.AddWithValue("$seed", seed);
            jobId = (long)cmd.ExecuteScalar()!;
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO job_items(job_id, seq, local_path, remote_path, size, status) VALUES($j, $q, $l, $r, $s, 0)";
            var pj = cmd.Parameters.AddWithValue("$j", jobId);
            var pq = cmd.Parameters.AddWithValue("$q", 0);
            var pl = cmd.Parameters.AddWithValue("$l", "");
            var pr = cmd.Parameters.AddWithValue("$r", "");
            var ps = cmd.Parameters.AddWithValue("$s", 0L);
            int seq = 0;
            foreach (var it in items)
            {
                pq.Value = seq++;
                pl.Value = it.Track.Path;
                pr.Value = it.RemotePath;
                ps.Value = it.Track.Size;
                cmd.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return jobId;
    }

    private const string JobSelect = """
        SELECT j.id, j.device_id, j.target_root, j.created, j.status, j.clear_target_pending, j.seed,
               COUNT(i.id), COALESCE(SUM(i.status = 1), 0), COALESCE(SUM(i.size), 0), COALESCE(SUM(CASE WHEN i.status = 1 THEN i.size END), 0)
        FROM jobs j LEFT JOIN job_items i ON i.job_id = j.id
        """;

    public TransferJob? GetJob(long jobId) => QueryJobs(JobSelect + " WHERE j.id = $id GROUP BY j.id", ("$id", jobId)).FirstOrDefault();

    /// <summary>Jobs not completed, newest first, optionally for one phone.</summary>
    public List<TransferJob> GetUnfinishedJobs(string? deviceId = null) =>
        QueryJobs(JobSelect + " WHERE j.status <> 3 AND ($d IS NULL OR j.device_id = $d) GROUP BY j.id ORDER BY j.id DESC",
            ("$d", (object?)deviceId ?? DBNull.Value));

    private List<TransferJob> QueryJobs(string sql, params (string, object)[] args)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<TransferJob>();
        while (r.Read())
            list.Add(new TransferJob(r.GetInt64(0), r.GetString(1), r.GetString(2), new DateTime(r.GetInt64(3), DateTimeKind.Utc),
                (JobStatus)r.GetInt32(4), r.GetInt32(5) != 0, r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt64(9), r.GetInt64(10)));
        return list;
    }

    public List<JobItem> GetItems(long jobId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, job_id, seq, local_path, remote_path, size, status, error FROM job_items WHERE job_id=$j ORDER BY seq";
        cmd.Parameters.AddWithValue("$j", jobId);
        using var r = cmd.ExecuteReader();
        var list = new List<JobItem>();
        while (r.Read())
            list.Add(new JobItem(r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetString(3), r.GetString(4), r.GetInt64(5),
                (ItemStatus)r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7)));
        return list;
    }

    public void SetItemStatus(long itemId, ItemStatus status, string? error = null) =>
        Exec("UPDATE job_items SET status=$s, error=$e WHERE id=$id", ("$s", (int)status), ("$e", (object?)error ?? DBNull.Value), ("$id", itemId));

    public void SetJobStatus(long jobId, JobStatus status) =>
        Exec("UPDATE jobs SET status=$s WHERE id=$id", ("$s", (int)status), ("$id", jobId));

    public void MarkTargetCleared(long jobId) =>
        Exec("UPDATE jobs SET clear_target_pending=0 WHERE id=$id", ("$id", jobId));

    public void DeleteJob(long jobId) => Exec("DELETE FROM jobs WHERE id=$id", ("$id", jobId));

    private void Exec(string sql, params (string, object)[] args)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }
}
