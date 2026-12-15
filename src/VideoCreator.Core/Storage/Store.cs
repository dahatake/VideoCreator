using Microsoft.Data.Sqlite;

namespace VideoCreator.Storage;

/// <summary>SQLite document store (PRD §20.4): one table, JSON documents keyed by kind/id with an optional parent.</summary>
public sealed class Store : IDisposable
{
    readonly string _cs;
    readonly object _gate = new();

    /// <summary>Serialize a document check and its writes/queue reservation without an intervening edit.</summary>
    public T Atomic<T>(Func<T> action) { lock (_gate) return action(); }
    public void Atomic(Action action) { lock (_gate) action(); }

    public Store(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        _cs = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString();
        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL;");
        Exec(c, "CREATE TABLE IF NOT EXISTS docs (kind TEXT NOT NULL, id TEXT NOT NULL, parent TEXT, json TEXT NOT NULL, updated TEXT NOT NULL, PRIMARY KEY(kind,id));");
        Exec(c, "CREATE INDEX IF NOT EXISTS ix_docs_parent ON docs(kind,parent);");
        // `updated` is stored after the (multi-MB) json column: without this covering index, reading a document's version or parent walks its whole JSON
        Exec(c, "CREATE INDEX IF NOT EXISTS ix_docs_version ON docs(kind,id,updated,parent);");
    }

    SqliteConnection Open() { var c = new SqliteConnection(_cs); c.Open(); return c; }
    static void Exec(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    /// <summary>Raised after any document was written or removed (on the writer's thread, outside the lock); used to keep project snapshots current.</summary>
    public event Action? Changed;
    void RaiseChanged() { try { Changed?.Invoke(); } catch (Exception) { /* a listener must never fail a write */ } }

    public void Put<T>(string kind, string id, string? parent, T doc)
    {
        lock (_gate)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO docs(kind,id,parent,json,updated) VALUES($k,$i,$p,$j,$u) ON CONFLICT(kind,id) DO UPDATE SET parent=$p,json=$j,updated=$u";
            cmd.Parameters.AddWithValue("$k", kind); cmd.Parameters.AddWithValue("$i", id);
            cmd.Parameters.AddWithValue("$p", (object?)parent ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$j", Json.Serialize(doc)); cmd.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        RaiseChanged();
    }

    /// <summary>Updates existing documents together, with new timestamps; a missing document rolls back the transaction.</summary>
    public void UpdateJson(params (string Kind, string Id, string Json)[] docs)
    {
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE docs SET json=$j, updated=$u WHERE kind=$k AND id=$i";
            var k = cmd.Parameters.Add("$k", SqliteType.Text); var i = cmd.Parameters.Add("$i", SqliteType.Text);
            var j = cmd.Parameters.Add("$j", SqliteType.Text); cmd.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToString("O"));
            foreach (var doc in docs)
            {
                k.Value = doc.Kind; i.Value = doc.Id; j.Value = doc.Json;
                if (cmd.ExecuteNonQuery() != 1) throw new KeyNotFoundException($"Document {doc.Kind}/{doc.Id} not found");
            }
            tx.Commit();
        }
        RaiseChanged();
    }

    /// <summary>Every document with its parent and update time (the whole store; snapshots filter it per project).</summary>
    public List<DocRow> Rows()
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT kind,id,parent,json,updated FROM docs";
        using var r = cmd.ExecuteReader(); var list = new List<DocRow>();
        while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4)));
        return list;
    }

    /// <summary>The given documents (by primary key); ones removed meanwhile are left out.</summary>
    public List<DocRow> Rows(IEnumerable<(string Kind, string Id)> keys)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT kind,id,parent,json,updated FROM docs WHERE kind=$k AND id=$i";
        var k = cmd.Parameters.Add("$k", SqliteType.Text); var i = cmd.Parameters.Add("$i", SqliteType.Text);
        var list = new List<DocRow>();
        foreach (var key in keys)
        {
            k.Value = key.Kind; i.Value = key.Id;
            using var r = cmd.ExecuteReader();
            if (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4)));
        }
        return list;
    }

    long _generation;
    /// <summary>Changes when documents are rewritten without a new update time (<see cref="ReplaceJson"/>, imports), so <see cref="Stamps"/> alone cannot tell.</summary>
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>
    /// What identifies each document's current version without reading it: kind, id, parent and update time (with <see cref="Generation"/>).
    /// The JSON is included only for jobs (small; their status decides what a project snapshot contains).
    /// </summary>
    public List<DocStamp> Stamps()
    {
        using var c = Open();
        var jobs = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id,json FROM docs WHERE kind=$job";
            cmd.Parameters.AddWithValue("$job", Kinds.Job);
            using var r = cmd.ExecuteReader();
            while (r.Read()) jobs[r.GetString(0)] = r.GetString(1);
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT kind,id,parent,updated FROM docs INDEXED BY ix_docs_version";
            using var r = cmd.ExecuteReader(); var list = new List<DocStamp>();
            while (r.Read())
            {
                var (kind, id) = (r.GetString(0), r.GetString(1));
                list.Add(new(kind, id, r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), kind == Kinds.Job ? jobs.GetValueOrDefault(id) : null));
            }
            return list;
        }
    }

    /// <summary>Adds documents that do not exist yet, keeping their update times, in one transaction. Existing documents are never overwritten. Returns the number added.</summary>
    public int Import(IEnumerable<DocRow> docs)
    {
        int n;
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            using var c = Open(); using var tx = c.BeginTransaction();
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO docs(kind,id,parent,json,updated) VALUES($k,$i,$p,$j,$u)";
            var k = cmd.Parameters.Add("$k", SqliteType.Text); var i = cmd.Parameters.Add("$i", SqliteType.Text); var p = cmd.Parameters.Add("$p", SqliteType.Text);
            var j = cmd.Parameters.Add("$j", SqliteType.Text); var u = cmd.Parameters.Add("$u", SqliteType.Text);
            n = 0;
            foreach (var d in docs) { k.Value = d.Kind; i.Value = d.Id; p.Value = (object?)d.Parent ?? DBNull.Value; j.Value = d.Json; u.Value = d.Updated; n += cmd.ExecuteNonQuery(); }
            tx.Commit();
            if (n > 0) Interlocked.Increment(ref _generation);
        }
        if (n > 0) RaiseChanged();
        return n;
    }

    /// <summary>Replaces a set of documents atomically, retaining unrelated documents and the imported update times.</summary>
    public int ReplaceDocuments(IEnumerable<(string Kind, string Id)> remove, IEnumerable<DocRow> docs)
    {
        var removed = remove.Distinct().ToList();
        var imported = docs.ToList();
        int changed;
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            using var c = Open(); using var tx = c.BeginTransaction();
            changed = 0;
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM docs WHERE kind=$k AND id=$i";
                var k = cmd.Parameters.Add("$k", SqliteType.Text); var i = cmd.Parameters.Add("$i", SqliteType.Text);
                foreach (var (kind, id) in removed) { k.Value = kind; i.Value = id; changed += cmd.ExecuteNonQuery(); }
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO docs(kind,id,parent,json,updated) VALUES($k,$i,$p,$j,$u)";
                var k = cmd.Parameters.Add("$k", SqliteType.Text); var i = cmd.Parameters.Add("$i", SqliteType.Text);
                var p = cmd.Parameters.Add("$p", SqliteType.Text); var j = cmd.Parameters.Add("$j", SqliteType.Text);
                var u = cmd.Parameters.Add("$u", SqliteType.Text);
                foreach (var d in imported)
                {
                    k.Value = d.Kind; i.Value = d.Id; p.Value = (object?)d.Parent ?? DBNull.Value;
                    j.Value = d.Json; u.Value = d.Updated; changed += cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();
            if (changed > 0) Interlocked.Increment(ref _generation);
        }
        if (changed > 0) RaiseChanged();
        return changed;
    }

    public T? Get<T>(string kind, string id) where T : class => GetJson(kind, id) is { } s ? Json.Deserialize<T>(s) : null;

    /// <summary>The stored JSON of a document, without deserializing it (null when it does not exist).</summary>
    public string? GetJson(string kind, string id)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json FROM docs WHERE kind=$k AND id=$i";
        cmd.Parameters.AddWithValue("$k", kind); cmd.Parameters.AddWithValue("$i", id);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>The parent a document was stored under (an edit plan's or job's project), without reading the document; null when it does not exist.</summary>
    public string? Parent(string kind, string id)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT parent FROM docs INDEXED BY ix_docs_version WHERE kind=$k AND id=$i";
        cmd.Parameters.AddWithValue("$k", kind); cmd.Parameters.AddWithValue("$i", id);
        return cmd.ExecuteScalar() as string;
    }

    const int MaxDerived = 4096;
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string Kind, string Id, string Name), (string Version, object Value)> _derived = new();

    /// <summary>
    /// A value computed from a document's JSON by <paramref name="compute"/>, kept until the document changes: a multi-MB edit plan is read and
    /// parsed once per version, not on every request. The version is the document's update time with <see cref="Generation"/>. Null when the
    /// document does not exist.
    /// </summary>
    public T? Derived<T>(string kind, string id, string name, Func<string, T> compute) where T : class
    {
        var version = Generation + "|";
        using var c = Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT updated FROM docs INDEXED BY ix_docs_version WHERE kind=$k AND id=$i";
            cmd.Parameters.AddWithValue("$k", kind); cmd.Parameters.AddWithValue("$i", id);
            if (cmd.ExecuteScalar() is not string updated) return null;
            if (_derived.TryGetValue((kind, id, name), out var hit) && hit.Version == version + updated) return (T)hit.Value;
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT json, updated FROM docs WHERE kind=$k AND id=$i";
            cmd.Parameters.AddWithValue("$k", kind); cmd.Parameters.AddWithValue("$i", id);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            var value = compute(r.GetString(0));
            if (_derived.Count >= MaxDerived) _derived.Clear();
            _derived[(kind, id, name)] = (version + r.GetString(1), value);
            return value;
        }
    }

    public List<T> List<T>(string kind, string? parent = null)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = parent == null ? "SELECT json FROM docs WHERE kind=$k ORDER BY updated DESC" : "SELECT json FROM docs WHERE kind=$k AND parent=$p ORDER BY updated DESC";
        cmd.Parameters.AddWithValue("$k", kind);
        if (parent != null) cmd.Parameters.AddWithValue("$p", parent);
        using var r = cmd.ExecuteReader(); var list = new List<T>();
        while (r.Read()) list.Add(Json.Deserialize<T>(r.GetString(0)));
        return list;
    }

    /// <summary>
    /// The documents under <paramref name="parent"/> whose top-level JSON <paramref name="field"/> equals <paramref name="value"/>, newest first;
    /// the others are filtered out by SQLite and never deserialized.
    /// </summary>
    public List<T> List<T>(string kind, string parent, string field, string value)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT json FROM docs WHERE kind=$k AND parent=$p AND json_extract(json, $f)=$v ORDER BY updated DESC";
        cmd.Parameters.AddWithValue("$k", kind); cmd.Parameters.AddWithValue("$p", parent);
        cmd.Parameters.AddWithValue("$f", "$." + field); cmd.Parameters.AddWithValue("$v", value);
        using var r = cmd.ExecuteReader(); var list = new List<T>();
        while (r.Read()) list.Add(Json.Deserialize<T>(r.GetString(0)));
        return list;
    }

    public List<string> Ids(string kind, string parent)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM docs WHERE kind=$k AND parent=$p";
        cmd.Parameters.AddWithValue("$k", kind); cmd.Parameters.AddWithValue("$p", parent);
        using var r = cmd.ExecuteReader(); var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>Every document as raw JSON (kind, id, json) — for whole-store maintenance such as path rewrites.</summary>
    public List<(string Kind, string Id, string Json)> RawAll()
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT kind,id,json FROM docs";
        using var r = cmd.ExecuteReader(); var list = new List<(string, string, string)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        return list;
    }

    /// <summary>
    /// Replaces the JSON of existing documents in one transaction (all or nothing). The <c>updated</c> time is kept,
    /// so "newest first" orderings (latest export, project list) are not disturbed by maintenance.
    /// </summary>
    public int ReplaceJson(IEnumerable<(string Kind, string Id, string Json)> docs)
    {
        int n;
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            using var c = Open(); using var tx = c.BeginTransaction();
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "UPDATE docs SET json=$j WHERE kind=$k AND id=$i";
            var k = cmd.Parameters.Add("$k", SqliteType.Text); var i = cmd.Parameters.Add("$i", SqliteType.Text); var j = cmd.Parameters.Add("$j", SqliteType.Text);
            n = 0;
            foreach (var (kind, id, json) in docs) { k.Value = kind; i.Value = id; j.Value = json; n += cmd.ExecuteNonQuery(); }
            tx.Commit();
            if (n > 0) Interlocked.Increment(ref _generation);
        }
        if (n > 0) RaiseChanged();
        return n;
    }

    /// <summary>Writes one document and deletes others in the same transaction (e.g. a finished export's record and its queue entry): both or neither.</summary>
    public void PutAndDelete<T>(string kind, string id, string? parent, T doc, IEnumerable<(string Kind, string Id)> delete)
    {
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using (var put = c.CreateCommand())
            {
                put.Transaction = tx;
                put.CommandText = "INSERT INTO docs(kind,id,parent,json,updated) VALUES($k,$i,$p,$j,$u) ON CONFLICT(kind,id) DO UPDATE SET parent=$p,json=$j,updated=$u";
                put.Parameters.AddWithValue("$k", kind); put.Parameters.AddWithValue("$i", id);
                put.Parameters.AddWithValue("$p", (object?)parent ?? DBNull.Value);
                put.Parameters.AddWithValue("$j", Json.Serialize(doc)); put.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToString("O"));
                put.ExecuteNonQuery();
            }
            using (var del = c.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM docs WHERE kind=$k AND id=$i";
                var k = del.Parameters.Add("$k", SqliteType.Text); var i = del.Parameters.Add("$i", SqliteType.Text);
                foreach (var (dk, di) in delete) { k.Value = dk; i.Value = di; del.ExecuteNonQuery(); }
            }
            tx.Commit();
        }
        RaiseChanged();
    }

    /// <summary>Deletes all the given documents in one transaction (all or nothing). Returns the number of rows removed.</summary>
    public int Delete(IEnumerable<(string Kind, string Id)> docs)
    {
        int n;
        lock (_gate)
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM docs WHERE kind=$k AND id=$i";
            var k = cmd.Parameters.Add("$k", SqliteType.Text); var i = cmd.Parameters.Add("$i", SqliteType.Text);
            n = 0;
            foreach (var (kind, id) in docs) { k.Value = kind; i.Value = id; n += cmd.ExecuteNonQuery(); }
            tx.Commit();
        }
        if (n > 0) RaiseChanged();
        return n;
    }

    /// <summary>Releases this database's pooled connections only; ClearAllPools would close the connections of every other store in the process.</summary>
    public void Dispose()
    {
        using var c = new SqliteConnection(_cs);
        SqliteConnection.ClearPool(c);
    }
}

public sealed record DocRow(string Kind, string Id, string? Parent, string Json, string Updated);

/// <summary>A document's identity and version (see <see cref="Store.Stamps"/>); <paramref name="Json"/> is set for jobs only.</summary>
public sealed record DocStamp(string Kind, string Id, string? Parent, string Updated, string? Json);

public static class Kinds
{
    public const string Project = "project", Asset = "asset", Rights = "rights", Job = "job", Candidate = "candidate", EditPlan = "editplan", Render = "render", Bgm = "bgm", BrandKit = "brandkit", Setting = "setting", QaRepair = "qarepair";
        /// <summary>A final export that was queued or rendering; kept until it finishes so a restart resumes it (NFR-REL-02). Never part of project snapshots.</summary>
        public const string ExportQueue = "exportqueue";
}

public static class StoreAssets
{
    /// <summary>A project's assets in a stable order (<see cref="Models.AssetRoles.InOrder"/>); <see cref="Store.List{T}"/> puts the last edited first.</summary>
    public static List<Models.SourceAsset> Assets(this Store store, string projectId) =>
        Models.AssetRoles.InOrder(store.List<Models.SourceAsset>(Kinds.Asset, projectId));
}
