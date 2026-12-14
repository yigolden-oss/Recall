using Microsoft.Data.Sqlite;

using Recall.Core;

namespace Recall.Sqlite;

public sealed partial class Store : IStore, IDisposable
{
    public const int SchemaVersion = 1;
    private const int ApplicationId = 0x5245434c; // RECL
    private readonly SqliteConnection _db;
    public Workspace Home { get; }

    public Store(Workspace home, bool writable, Func<(Profile? Profile, string? Warning)>? initial = null, bool snapshot = false)
    {
        Home = home;
        bool empty = !writable && !File.Exists(home.Database);
        // ReadOnly alone creates a WAL and shared-memory file. Only use immutable
        // while the caller excludes writers and there are no unapplied WAL frames.
        string dataSource = home.Database;
        if (snapshot && !empty)
        {
            var wal = new FileInfo(dataSource + "-wal");
            if (!wal.Exists || wal.Length == 0)
            {
                dataSource = new Uri(dataSource).AbsoluteUri + "?immutable=1";
            }
            else if (!File.Exists(dataSource + "-shm"))
            {
                throw new IOException("Uncheckpointed database. Run a management command before previewing changes.");
            }
        }
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = empty ? ":memory:" : dataSource,
            Mode = empty ? SqliteOpenMode.Memory : writable ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
            Pooling = false,
            ForeignKeys = true
        }.ToString());
        try
        {
            _db.Open();
            int version = One("PRAGMA user_version", r => r.GetInt32(0));
            if (version == 0 && (writable || empty))
            {
                if (writable)
                {
                    Execute("PRAGMA journal_mode=WAL");
                }

                (Profile? profile, string? warning) = initial?.Invoke() ?? default;
                Transaction(() =>
                {
                    Execute(Schema);
                    Execute($"PRAGMA application_id={ApplicationId}");
                    Execute($"PRAGMA user_version={SchemaVersion}");
                    Execute("INSERT INTO state VALUES(1,$gen,0,$key,$fingerprint,$warning)",
                        ("$gen", Id.New("generation")), ("$key", profile?.Key), ("$fingerprint", profile?.Fingerprint), ("$warning", warning));
                });
            }
            else if (version != SchemaVersion || One("PRAGMA application_id", r => r.GetInt32(0)) != ApplicationId)
            {
                throw new InvalidOperationException($"Unsupported Recall database (version {version}). Use a new RECALL_HOME for this build.");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose() => _db.Dispose();

    private SqliteCommand Command(string sql, params (string, object?)[] parameters)
    {
        SqliteCommand command = _db.CreateCommand();
        command.CommandText = sql;
        foreach ((string? name, object? value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private void Execute(string sql, params (string, object?)[] parameters)
    {
        using SqliteCommand command = Command(sql, parameters);
        command.ExecuteNonQuery();
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string, object?)[] parameters)
    {
        using SqliteCommand command = Command(sql, parameters);
        using SqliteDataReader reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    private T One<T>(string sql, Func<SqliteDataReader, T> read, params (string, object?)[] parameters)
        => Query(sql, read, parameters).Single();

    private void Transaction(Action action)
    {
        // Keep SQLite transactions confined to the actual write, outside extraction and inference.
        Execute("BEGIN IMMEDIATE");
        try
        {
            action();
            Execute("COMMIT");
        }
        catch
        {
            if (_db.Handle is { } handle && SQLitePCL.raw.sqlite3_get_autocommit(handle) == 0)
            {
                Execute("ROLLBACK");
            }

            throw;
        }
    }

    private static string? Optional(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : row.GetString(i);

    public IndexState State() => One("""
        SELECT generation,sequence,model,fingerprint,(SELECT count(*) FROM pending),warning FROM state
        """, r => new IndexState(r.GetString(0), r.GetInt64(1),
            r.IsDBNull(2) ? null : new Profile(r.GetString(2), r.GetString(3)), r.GetInt32(4), Optional(r, 5)));

    public Collection[] Collections()
    {
        List<(string Id, string Name, int Count, int Pending, Source? Source)> rows = Query("""
            SELECT c.id,c.name,(SELECT count(*) FROM documents WHERE collection=c.id),
                (SELECT count(*) FROM pending WHERE collection=c.id),s.id,s.name,s.folder,s.status
            FROM collections c LEFT JOIN sources s ON s.collection=c.id
            ORDER BY c.name,s.name
            """, r => (Id: r.GetString(0), Name: r.GetString(1), Count: r.GetInt32(2), Pending: r.GetInt32(3),
            Source: r.IsDBNull(4) ? null : new Source(r.GetString(4), r.GetString(5), r.GetBoolean(6), Optional(r, 7))));
        return [.. rows.GroupBy(x => (x.Id, x.Name, x.Count, x.Pending))
            .Select(g => new Collection(g.Key.Id, g.Key.Name, g.Key.Count, g.Key.Pending, [.. g.Select(x => x.Source).OfType<Source>()]))];
    }

    public void Create(string name) => Execute("INSERT INTO collections VALUES($id,$name)", ("$id", Id.New("col")), ("$name", name));

    public void Remove(Collection collection) => Transaction(() =>
    {
        Execute("""
            INSERT INTO pending(collection,document,revision,deleted)
            SELECT collection,id,revision,1 FROM documents WHERE collection=$id
            """, ("$id", collection.Id));
        Execute("DELETE FROM collections WHERE id=$id", ("$id", collection.Id));
    });

    private const string Schema = """
        CREATE TABLE collections(id TEXT PRIMARY KEY, name TEXT UNIQUE NOT NULL) STRICT;
        CREATE TABLE sources(
          id TEXT PRIMARY KEY, collection TEXT NOT NULL REFERENCES collections ON DELETE CASCADE,
          name TEXT NOT NULL CHECK(name NOT IN ('', '.', '..') AND name NOT GLOB '*[/:\]*'),
          folder INTEGER NOT NULL CHECK(folder IN (0,1)), status TEXT, UNIQUE(collection,name), UNIQUE(collection,id)
        ) STRICT;
        CREATE TABLE documents(
          id TEXT PRIMARY KEY, collection TEXT NOT NULL, source TEXT NOT NULL,
          path TEXT NOT NULL CHECK(path NOT GLOB '*[:\]*' AND instr('/'||path||'/', '//')=0
            AND instr('/'||path||'/', '/./')=0 AND instr('/'||path||'/', '/../')=0),
          title TEXT NOT NULL, hash TEXT NOT NULL, processing TEXT NOT NULL, revision INTEGER NOT NULL,
          text TEXT NOT NULL, locations TEXT NOT NULL,
          FOREIGN KEY(collection,source) REFERENCES sources(collection,id) ON DELETE CASCADE,
          UNIQUE(collection,source,path)
        ) STRICT;
        CREATE TABLE chunks(
          id TEXT PRIMARY KEY, document TEXT NOT NULL REFERENCES documents ON DELETE CASCADE, revision INTEGER NOT NULL,
          ordinal INTEGER NOT NULL, heading TEXT, start INTEGER NOT NULL, end INTEGER NOT NULL,
          page INTEGER, first_line INTEGER, last_line INTEGER, text TEXT NOT NULL, UNIQUE(document,ordinal)
        ) STRICT;
        CREATE TABLE state(
          id INTEGER PRIMARY KEY CHECK(id=1), generation TEXT NOT NULL, sequence INTEGER NOT NULL,
          model TEXT, fingerprint TEXT, warning TEXT
        ) STRICT;
        CREATE TABLE pending(
          sequence INTEGER PRIMARY KEY AUTOINCREMENT, collection TEXT NOT NULL,
          document TEXT NOT NULL, revision INTEGER NOT NULL, deleted INTEGER NOT NULL
        ) STRICT;
        CREATE INDEX pending_collection ON pending(collection);
        """;
}
