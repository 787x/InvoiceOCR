using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Invoice.Core;

public record MoveJournal(long Id, long RowId, string From, string To, string Hash, string Identity, bool Undo,
    MoveState State, string Message, DateTimeOffset Time);
public record ExportRecord(long JobId, string Path, DateTimeOffset Time, string State, string Message);

public sealed class Store : IDisposable
{
    private readonly SqliteConnection db;
    private SqliteTransaction? transaction;

    public Store(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        db = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
        using var version = Command("PRAGMA user_version;");
        var schema = (long)version.ExecuteScalar()!;
        if (schema > 5) throw new InvalidOperationException("本地数据库来自较新的软件版本。");
        if (schema == 0)
        {
            Atomic(() => Execute("""
                CREATE TABLE jobs(id INTEGER PRIMARY KEY, data TEXT NOT NULL);
                CREATE TABLE rows(id INTEGER PRIMARY KEY, job_id INTEGER NOT NULL REFERENCES jobs(id),
                    data TEXT NOT NULL);
                CREATE INDEX rows_job ON rows(job_id);
                CREATE INDEX rows_exported ON rows(job_id) WHERE json_extract(data,'$.Export')=1;
                CREATE TABLE cache(hash TEXT NOT NULL, version TEXT NOT NULL, data TEXT NOT NULL, PRIMARY KEY(hash, version));
                CREATE TABLE moves(id INTEGER PRIMARY KEY, row_id INTEGER NOT NULL REFERENCES rows(id), data TEXT NOT NULL, pending INTEGER NOT NULL);
                CREATE INDEX moves_row ON moves(row_id);
                CREATE TABLE exports(id INTEGER PRIMARY KEY, job_id INTEGER NOT NULL REFERENCES jobs(id), data TEXT NOT NULL);
                CREATE TABLE reviews(id INTEGER PRIMARY KEY, row_id INTEGER NOT NULL REFERENCES rows(id), data TEXT NOT NULL);
                CREATE INDEX reviews_row ON reviews(row_id, id);
                CREATE TABLE settings(id INTEGER PRIMARY KEY CHECK(id=1), data TEXT NOT NULL);
                PRAGMA user_version=1;
                """));
        }
        if (schema < 2)
            Atomic(() => Execute("""
                CREATE TABLE IF NOT EXISTS classification_cache(
                    hash TEXT NOT NULL, version TEXT NOT NULL, data TEXT NOT NULL, PRIMARY KEY(hash, version));
                PRAGMA user_version=2;
                """));
        if (schema < 4)
            Atomic(() => Execute("""
                UPDATE rows SET data=json_set(data,'$.Export',2)
                WHERE json_extract(data,'$.Export')=1 AND job_id IN (
                    SELECT job_id FROM rows
                    WHERE json_extract(data,'$.Classification.Source') IN (1,2)
                    AND json_extract(data,'$.Classification.Algorithm') IS NOT $a
                    AND json_extract(data,'$.Classification.Category') IS NOT NULL
                );
                PRAGMA user_version=4;
                """, InvoiceClassification.Version));
        if (schema < 5)
            Atomic(() => Execute("""
                CREATE TABLE IF NOT EXISTS cloud_cache(
                    hash TEXT NOT NULL, version TEXT NOT NULL, data TEXT NOT NULL, PRIMARY KEY(hash, version));
                CREATE TABLE IF NOT EXISTS derived_files(
                    path TEXT PRIMARY KEY COLLATE NOCASE, hash TEXT NOT NULL, data TEXT NOT NULL);
                PRAGMA user_version=5;
                """));
    }

    public void Dispose() => db.Dispose();
    public void Atomic(Action action)
    {
        if (transaction is not null) { action(); return; }
        using var tx = db.BeginTransaction();
        transaction = tx;
        try { action(); tx.Commit(); }
        finally { transaction = null; }
    }

    public Preferences ReadPreferences() => WithCloudSecrets(
        Query<Preferences>("SELECT data FROM settings WHERE id=1;").SingleOrDefault() ?? new(), WindowsCredentials.Unprotect);
    public void SavePreferences(Preferences settings) =>
        Execute("INSERT OR REPLACE INTO settings(id,data) VALUES(1,$a);",
            Pack(WithCloudSecrets(settings with { Classification = settings.Classification?.Validate() }, WindowsCredentials.Protect)));

    private static Preferences WithCloudSecrets(Preferences settings, Func<string, string> transform)
    {
        return settings.Cloud is { } cloud
            ? settings with { Cloud = cloud with { Primary = Apply(cloud.Primary), Backup = Apply(cloud.Backup) } } : settings;

        CloudModel? Apply(CloudModel? model) => model is null ? null : model with { ApiKey = transform(model.ApiKey) };
    }
    public IReadOnlyList<Job> Jobs() => Query<Job>("SELECT data FROM jobs ORDER BY id DESC;");
    public Job GetJob(long id) => Query<Job>("SELECT data FROM jobs WHERE id=$a;", id).Single();
    public Job AddJob(string folder, JobSettings settings)
    {
        var target = Normalize.OptionalTargetTaxIds(settings.BuyerTaxId) ?? throw new ArgumentException(Normalize.TargetTaxIdHint);
        settings = settings with { BuyerTaxId = target, Classification = (settings.Classification ?? ClassificationSettings.Defaults).Validate() };
        Job job = new(0, folder, settings, DateTimeOffset.Now, false);
        Atomic(() =>
        {
            Execute("INSERT INTO jobs(data) VALUES('');");
            job = job with { Id = LastId() };
            SaveJob(job);
        });
        return job;
    }
    public void SaveJob(Job job) => Execute("UPDATE jobs SET data=$a WHERE id=$b;", Pack(job), job.Id);
    internal void BeginScan(Job job) => Atomic(() =>
    {
        SaveJob(job with { Finished = false });
        InvalidateExport(job.Id);
        Execute("""
            UPDATE rows SET data=json_set(data,'$.Validation',$b,'$.Message',$c,'$.DuplicateContentOf',NULL)
            WHERE job_id=$a;
            """, job.Id, (int)ValidationState.AwaitingScan, "待本轮重新核对。");
    });
    public IReadOnlyList<InvoiceRow> Rows(long job)
    {
        var rows = Query<InvoiceRow>("SELECT data FROM rows WHERE job_id=$a AND COALESCE(json_extract(data,'$.Superseded'),0)=0 ORDER BY id;", job);
        var protectedPaths = PendingFilePaths();
        return protectedPaths.Count == 0 ? rows : rows.Select(row =>
            row with { RecoveryProtected = IsProtectedPath(protectedPaths, row.CurrentPath) }).ToArray();
    }
    public InvoiceRow GetRow(long id) => Query<InvoiceRow>("SELECT data FROM rows WHERE id=$a;", id).Single();
    public InvoiceRow AddRow(long job, string path)
    {
        InvoiceRow row = new(0, job, path, path, null, null, null, ValidationState.AwaitingScan, "尚未处理。",
            MoveState.None, ExportState.None, "");
        Atomic(() =>
        {
            Execute("INSERT INTO rows(job_id,data) VALUES($a,'{}');", job);
            row = row with { Id = LastId() };
            SaveRow(row);
        });
        return row;
    }
    public void SaveRow(InvoiceRow row) => Execute("UPDATE rows SET data=$a WHERE id=$b;", Pack(row), row.Id);

    public Recognition? Cache(string hash, string version) =>
        Query<Recognition>("SELECT data FROM cache WHERE hash=$a AND version=$b;", hash, version).SingleOrDefault();
    public void SaveCache(string hash, Recognition value) =>
        Execute("INSERT OR REPLACE INTO cache(hash,version,data) VALUES($a,$b,$c);", hash, value.Version, Pack(value));

    internal CloudDocument? CachedCloud(string hash, string version) => Query<CloudDocument>(
        "SELECT data FROM cloud_cache WHERE hash=$a AND version=$b;", hash, version).SingleOrDefault();
    internal void SaveCloud(string hash, string version, CloudDocument value) => Execute(
        "INSERT OR REPLACE INTO cloud_cache(hash,version,data) VALUES($a,$b,$c);", hash, version, Pack(value));

    internal IReadOnlyList<InvoiceRow> SourceChildren(long jobId, long sourceId) => Query<InvoiceRow>("""
        SELECT data FROM rows WHERE job_id=$a AND json_extract(data,'$.ParentSourceId')=$b ORDER BY id;
        """, jobId, sourceId);

    internal IReadOnlyList<DerivedInvoiceFile> DerivedFiles() => Query<DerivedInvoiceFile>("SELECT data FROM derived_files;");
    internal void SaveDerived(DerivedInvoiceFile file) => Execute(
        "INSERT INTO derived_files(path,hash,data) VALUES($a,$b,$c) ON CONFLICT(path) DO UPDATE SET hash=$b,data=$c;",
        file.Path, file.Hash, Pack(file));
    internal void RemoveDerived(string path) => Execute("DELETE FROM derived_files WHERE path=$a;", path);

    internal ClassificationResult? CachedClassification(string hash, string version) =>
        Query<ClassificationResult>("SELECT data FROM classification_cache WHERE hash=$a AND version=$b;", hash, version).SingleOrDefault();
    internal void CacheClassification(string version, ClassificationResult result) =>
        Execute("INSERT OR REPLACE INTO classification_cache(hash,version,data) VALUES($a,$b,$c);", result.Hash, version, Pack(result));

    // Manual choices belong to one invoice row, unlike reusable model predictions.
    internal ClassificationResult? ManualCategoryFor(long rowId, string hash) =>
        CachedClassification(hash, $"manual/{rowId}");

    internal void RememberCategory(InvoiceRow row)
    {
        if (row.Hash is not { } hash) return;
        string key = $"manual/{row.Id}";
        if (row.Classification is { Source: ClassificationSource.Manual } manual && manual.Hash == hash)
            CacheClassification(key, manual);
        else
            Execute("DELETE FROM classification_cache WHERE hash=$a AND version=$b;", hash, key);
    }

    public MoveJournal PrepareMove(InvoiceRow row, string target, string identity, bool undo, string? expectedHash = null)
    {
        MoveJournal move = new(0, row.Id, row.CurrentPath, target, expectedHash ?? row.Hash!, identity, undo,
            MoveState.Pending, "已记录，等待文件操作结果。", DateTimeOffset.Now);
        Atomic(() =>
        {
            var protectedPaths = PendingFilePaths();
            if (IsProtectedPath(protectedPaths, move.From) || IsProtectedPath(protectedPaths, move.To))
                throw new IOException("源路径或目标路径涉及尚待恢复的文件操作。");
            Execute("INSERT INTO moves(row_id,data,pending) VALUES($a,'',1);", row.Id);
            move = move with { Id = LastId() };
            SaveMove(move);
            InvalidateExport(row.JobId);
            SaveRow(GetRow(row.Id) with { Move = MoveState.Pending, FileMessage = move.Message });
        });
        return move;
    }
    public void SaveMove(MoveJournal move) =>
        Execute("UPDATE moves SET data=$a,pending=$b WHERE id=$c;", Pack(move),
            move.State == MoveState.Pending ? 1 : 0, move.Id);
    public IReadOnlyList<MoveJournal> PendingMoves() =>
        Query<MoveJournal>("SELECT data FROM moves WHERE pending=1 ORDER BY id;");
    internal HashSet<string> PendingFilePaths() =>
        CollectRecoveryPaths(PendingMoves().SelectMany(move => new[] { move.From, move.To }));

    private static HashSet<string> CollectRecoveryPaths(IEnumerable<string> endpoints)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in endpoints)
        {
            paths.Add(RecoveryPath(path));
            if (LockedFile.ResolvePath(path) is { } resolved) paths.Add(RecoveryPath(resolved));
        }
        return paths;
    }

    // Called in the transaction releasing the journal. Preserve cached recognition and invalidate only the affected snapshots.
    internal void RequireRescanAfterMove(MoveJournal move, bool recovered, bool success)
    {
        var paths = CollectRecoveryPaths([move.From, move.To]);
        var rows = recovered
            ? Query<InvoiceRow>("SELECT data FROM rows;")
            : Query<InvoiceRow>("""
                SELECT data FROM rows WHERE job_id<>(SELECT job_id FROM rows WHERE id=$a)
                    OR json_extract(data,'$.Validation')=$b;
                """, move.RowId, (int)ValidationState.AwaitingScan);
        var affected = new HashSet<long>();
        const string reason = "文件操作保护已解除，请重新扫描并核对文件及发票资格。";
        foreach (var row in rows.Where(row => IsProtectedPath(paths, row.CurrentPath)))
        {
            // Follow only the journaled source, never another copy with identical bytes.
            bool follow = success && (row.Hash ?? row.LastReadableHash) == move.Hash &&
                (row.FileIdentity is null ? row.CurrentPath == move.From :
                    row.FileIdentity == move.Identity && StringComparer.OrdinalIgnoreCase.Equals(row.CurrentPath, move.From));
            SaveRow(row with { CurrentPath = follow ? move.To : row.CurrentPath,
                FileIdentity = follow ? move.Identity : row.FileIdentity,
                Validation = ValidationState.AwaitingScan, Message = reason, DuplicateContentOf = null });
            affected.Add(row.JobId);
        }
        var legacyJobs = recovered ? Query<ExportRecord>("""
            SELECT data FROM exports WHERE json_extract(data,'$.State')='扫描警告'
                AND json_extract(data,'$.Message') LIKE '已跳过涉及待恢复文件操作的%';
            """).Select(entry => entry.JobId).ToHashSet() : [];
        foreach (var job in Jobs())
        {
            var skipped = (job.RecoveryDeferredPaths ?? []).Where(path => IsProtectedPath(paths, path)).ToArray();
            // Older scans logged only the count. Require a rescan if a released endpoint is in their scan scope.
            if (job.RecoveryDeferredPaths is null && legacyJobs.Contains(job.Id))
            {
                var folders = CollectRecoveryPaths([job.Folder]);
                skipped = new[] { move.From, move.To }.Where(path =>
                    CollectRecoveryPaths([path]).Any(endpoint => folders.Any(folder =>
                        job.Settings.Recursive
                            ? endpoint.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar,
                                StringComparison.OrdinalIgnoreCase)
                            : StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(endpoint), Path.TrimEndingDirectorySeparator(folder))))).ToArray();
            }
            if (!affected.Contains(job.Id) && skipped.Length == 0) continue;
            SaveJob(job with { Finished = false, RecoveryDeferredPaths = job.RecoveryDeferredPaths ?? skipped });
            InvalidateExport(job.Id);
            foreach (var path in skipped)
                SaveExport(new(job.Id, path, DateTimeOffset.Now, "恢复后待重扫", reason));
        }
    }

    internal static bool IsProtectedPath(HashSet<string> protectedPaths, string path) => protectedPaths.Count != 0 &&
        (protectedPaths.Contains(RecoveryPath(path)) ||
         LockedFile.ResolvePath(path) is { } resolved && protectedPaths.Contains(RecoveryPath(resolved)));

    private static string RecoveryPath(string path)
    {
        path = Path.GetFullPath(path);
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && Path.IsPathFullyQualified(path[4..])) return path[4..];
        return path;
    }
    public IReadOnlyList<MoveJournal> Moves(long row) =>
        Query<MoveJournal>("SELECT data FROM moves WHERE row_id=$a ORDER BY id DESC;", row);
    public IReadOnlyList<MoveJournal> JobMoves(long job) =>
        Query<MoveJournal>("SELECT m.data FROM moves m JOIN rows r ON m.row_id=r.id WHERE r.job_id=$a ORDER BY m.id;", job);

    public void SaveReview(long rowId, ManualReview review)
    {
        Execute("INSERT INTO reviews(row_id,data) VALUES($a,$b);", rowId, Pack(review));
    }
    public ManualReview? ReviewFor(long rowId, string hash) => Query<ManualReview>(
        "SELECT data FROM reviews WHERE row_id=$a AND json_extract(data,'$.ContentHash')=$b ORDER BY id DESC LIMIT 1;", rowId, hash)
        .SingleOrDefault();

    public void SaveExport(ExportRecord export) =>
        Execute("INSERT INTO exports(job_id,data) VALUES($a,$b);", export.JobId, Pack(export));
    public IReadOnlyList<ExportRecord> Exports(long job) =>
        Query<ExportRecord>("SELECT data FROM exports WHERE job_id=$a ORDER BY id DESC;", job);

    public void InvalidateExport(long job) =>
        Execute("UPDATE rows SET data=json_set(data,'$.Export',2) WHERE job_id=$a AND json_extract(data,'$.Export')=1;", job);

    private long LastId()
    {
        using var command = Command("SELECT last_insert_rowid();");
        return (long)command.ExecuteScalar()!;
    }
    internal static string Pack<T>(T value) => JsonSerializer.Serialize(value);
    private List<T> Query<T>(string sql, params object[] parameters)
    {
        using var command = Command(sql, parameters);
        using var reader = command.ExecuteReader();
        var results = new List<T>();
        while (reader.Read()) results.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
        return results;
    }
    private void Execute(string sql, params object[] parameters)
    {
        using var command = Command(sql, parameters);
        command.ExecuteNonQuery();
    }
    private SqliteCommand Command(string sql, params object[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (int i = 0; i < parameters.Length; i++)
            command.Parameters.AddWithValue("$" + (char)('a' + i), parameters[i]);
        return command;
    }
}
