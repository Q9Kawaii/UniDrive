using Microsoft.Data.Sqlite;

namespace UniDrive.Core;

public sealed class MetadataIndex : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _lock = new();

    public MetadataIndex(string dbPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _db = new SqliteConnection($"Data Source={dbPath}");
        _db.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("PRAGMA synchronous=NORMAL;");
        Exec(@"
CREATE TABLE IF NOT EXISTS accounts (
  id TEXT PRIMARY KEY, kind INTEGER NOT NULL, display_name TEXT NOT NULL, email TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS items (
  account_id TEXT NOT NULL, remote_id TEXT NOT NULL, parent_remote_id TEXT, name TEXT NOT NULL,
  is_folder INTEGER NOT NULL, size INTEGER NOT NULL, created INTEGER NOT NULL, modified INTEGER NOT NULL,
  etag TEXT, mime TEXT,
  PRIMARY KEY (account_id, remote_id));
CREATE INDEX IF NOT EXISTS ix_items_parent ON items(account_id, parent_remote_id);
CREATE INDEX IF NOT EXISTS ix_items_parent_name ON items(account_id, parent_remote_id, name COLLATE NOCASE);
CREATE TABLE IF NOT EXISTS sync_state (
  account_id TEXT PRIMARY KEY, root_id TEXT, cursor TEXT);");
    }

    private void Exec(string sql)
    {
        using var c = _db.CreateCommand();
        c.CommandText = sql;
        c.ExecuteNonQuery();
    }

    public void UpsertAccount(Account a)
    {
        lock (_lock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = @"INSERT INTO accounts(id,kind,display_name,email) VALUES($i,$k,$d,$e)
ON CONFLICT(id) DO UPDATE SET kind=$k, display_name=$d, email=$e";
            c.Parameters.AddWithValue("$i", a.Id);
            c.Parameters.AddWithValue("$k", (int)a.Kind);
            c.Parameters.AddWithValue("$d", a.DisplayName);
            c.Parameters.AddWithValue("$e", a.Email);
            c.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<Account> GetAccounts()
    {
        lock (_lock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT id,kind,display_name,email FROM accounts ORDER BY display_name";
            using var r = c.ExecuteReader();
            var list = new List<Account>();
            while (r.Read())
                list.Add(new Account(r.GetString(0), (ProviderKind)r.GetInt32(1), r.GetString(2), r.GetString(3)));
            return list;
        }
    }

    public void RemoveAccount(string accountId)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            foreach (var t in new[] { "items", "sync_state" })
            {
                using var c = _db.CreateCommand();
                c.Transaction = tx;
                c.CommandText = $"DELETE FROM {t} WHERE account_id=$a";
                c.Parameters.AddWithValue("$a", accountId);
                c.ExecuteNonQuery();
            }
            using (var c = _db.CreateCommand())
            {
                c.Transaction = tx;
                c.CommandText = "DELETE FROM accounts WHERE id=$a";
                c.Parameters.AddWithValue("$a", accountId);
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void UpsertItems(IEnumerable<RemoteItem> items)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            using var c = _db.CreateCommand();
            c.Transaction = tx;
            c.CommandText = @"INSERT INTO items(account_id,remote_id,parent_remote_id,name,is_folder,size,created,modified,etag,mime)
VALUES($a,$r,$p,$n,$f,$s,$c,$m,$e,$t)
ON CONFLICT(account_id,remote_id) DO UPDATE SET parent_remote_id=$p,name=$n,is_folder=$f,size=$s,created=$c,modified=$m,etag=$e,mime=$t";
            var pa = c.Parameters.Add("$a", SqliteType.Text);
            var pr = c.Parameters.Add("$r", SqliteType.Text);
            var pp = c.Parameters.Add("$p", SqliteType.Text);
            var pn = c.Parameters.Add("$n", SqliteType.Text);
            var pf = c.Parameters.Add("$f", SqliteType.Integer);
            var ps = c.Parameters.Add("$s", SqliteType.Integer);
            var pc = c.Parameters.Add("$c", SqliteType.Integer);
            var pm = c.Parameters.Add("$m", SqliteType.Integer);
            var pe = c.Parameters.Add("$e", SqliteType.Text);
            var pt = c.Parameters.Add("$t", SqliteType.Text);
            foreach (var i in items)
            {
                pa.Value = i.AccountId;
                pr.Value = i.RemoteId;
                pp.Value = (object?)i.ParentRemoteId ?? DBNull.Value;
                pn.Value = i.Name;
                pf.Value = i.IsFolder ? 1 : 0;
                ps.Value = i.Size;
                pc.Value = i.Created.ToUnixTimeMilliseconds();
                pm.Value = i.Modified.ToUnixTimeMilliseconds();
                pe.Value = (object?)i.ETag ?? DBNull.Value;
                pt.Value = (object?)i.MimeType ?? DBNull.Value;
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void DeleteItems(string accountId, IEnumerable<string> remoteIds)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            using var c = _db.CreateCommand();
            c.Transaction = tx;
            c.CommandText = "DELETE FROM items WHERE account_id=$a AND remote_id=$r";
            c.Parameters.AddWithValue("$a", accountId);
            var pr = c.Parameters.Add("$r", SqliteType.Text);
            foreach (var id in remoteIds)
            {
                pr.Value = id;
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public long CountItems(string accountId)
    {
        lock (_lock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = "SELECT COUNT(*) FROM items WHERE account_id=$a";
            c.Parameters.AddWithValue("$a", accountId);
            return (long)c.ExecuteScalar()!;
        }
    }

    private const string Cols = "account_id,remote_id,parent_remote_id,name,is_folder,size,created,modified,etag,mime";

    private static RemoteItem Read(SqliteDataReader r) => new()
    {
        AccountId = r.GetString(0),
        RemoteId = r.GetString(1),
        ParentRemoteId = r.IsDBNull(2) ? null : r.GetString(2),
        Name = r.GetString(3),
        IsFolder = r.GetInt32(4) != 0,
        Size = r.GetInt64(5),
        Created = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)),
        Modified = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7)),
        ETag = r.IsDBNull(8) ? null : r.GetString(8),
        MimeType = r.IsDBNull(9) ? null : r.GetString(9),
    };

    public RemoteItem? GetItem(string accountId, string remoteId)
    {
        lock (_lock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = $"SELECT {Cols} FROM items WHERE account_id=$a AND remote_id=$r";
            c.Parameters.AddWithValue("$a", accountId);
            c.Parameters.AddWithValue("$r", remoteId);
            using var r = c.ExecuteReader();
            return r.Read() ? Read(r) : null;
        }
    }

    public IReadOnlyList<RemoteItem> GetChildren(string accountId, string parentRemoteId)
    {
        lock (_lock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = $"SELECT {Cols} FROM items WHERE account_id=$a AND parent_remote_id=$p";
            c.Parameters.AddWithValue("$a", accountId);
            c.Parameters.AddWithValue("$p", parentRemoteId);
            using var r = c.ExecuteReader();
            var list = new List<RemoteItem>();
            while (r.Read()) list.Add(Read(r));
            return list;
        }
    }

    public RemoteItem? GetChildByName(string accountId, string parentRemoteId, string name)
    {
        lock (_lock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = $"SELECT {Cols} FROM items WHERE account_id=$a AND parent_remote_id=$p AND name=$n COLLATE NOCASE LIMIT 1";
            c.Parameters.AddWithValue("$a", accountId);
            c.Parameters.AddWithValue("$p", parentRemoteId);
            c.Parameters.AddWithValue("$n", name);
            using var r = c.ExecuteReader();
            return r.Read() ? Read(r) : null;
        }
    }

    private string? GetState(string accountId, string col)
    {
        lock (_lock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = $"SELECT {col} FROM sync_state WHERE account_id=$a";
            c.Parameters.AddWithValue("$a", accountId);
            var v = c.ExecuteScalar();
            return v is null or DBNull ? null : (string)v;
        }
    }

    private void SetState(string accountId, string col, string value)
    {
        lock (_lock)
        {
            using var c = _db.CreateCommand();
            c.CommandText = $"INSERT INTO sync_state(account_id,{col}) VALUES($a,$v) ON CONFLICT(account_id) DO UPDATE SET {col}=$v";
            c.Parameters.AddWithValue("$a", accountId);
            c.Parameters.AddWithValue("$v", value);
            c.ExecuteNonQuery();
        }
    }

    public string? GetRootId(string accountId) => GetState(accountId, "root_id");
    public void SetRootId(string accountId, string rootId) => SetState(accountId, "root_id", rootId);
    public string? GetCursor(string accountId) => GetState(accountId, "cursor");
    public void SetCursor(string accountId, string cursor) => SetState(accountId, "cursor", cursor);

    public void Dispose()
    {
        lock (_lock) _db.Dispose();
    }
}
