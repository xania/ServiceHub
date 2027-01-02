using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ServiceHub.Translation;

internal sealed class TranslationStore : ITranslationRequestLanguages
{
    private readonly string connectionString;

    public TranslationStore(string directory)
    {
        var path = TranslationModule.DatabasePath(directory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString();
        using var connection = Open();
        using var command = Command(connection, """
            CREATE TABLE IF NOT EXISTS translation_requests (
                id TEXT PRIMARY KEY, owner TEXT NOT NULL, workspace TEXT NOT NULL,
                revision TEXT NOT NULL, draft BLOB NOT NULL, shared BLOB, delivery BLOB,
                closed INTEGER NOT NULL DEFAULT 0, accepted INTEGER NOT NULL DEFAULT 0,
                generation INTEGER NOT NULL DEFAULT 1
            );
            CREATE INDEX IF NOT EXISTS translation_requests_owner ON translation_requests(owner, workspace);
            """);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<Guid> List(TranslationOwner owner)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT id FROM translation_requests WHERE owner = $owner AND workspace = $workspace ORDER BY id
            """, ("$owner", owner.UserId), ("$workspace", owner.WorkspaceId));
        using var reader = command.ExecuteReader();
        var requests = new List<Guid>();
        while (reader.Read())
            requests.Add(Guid.Parse(reader.GetString(0)));
        return requests;
    }

    public TranslationLanguagePair? FrozenPair(Guid requestId)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT json_extract(CAST(draft AS TEXT), '$.SourceLanguage'),
                   json_extract(CAST(draft AS TEXT), '$.TargetLanguage')
            FROM translation_requests WHERE id = $id AND shared IS NOT NULL
            """, ("$id", requestId));
        using var reader = command.ExecuteReader();
        return reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1)
            ? new(reader.GetString(0), reader.GetString(1)) : null;
    }

    public TranslationOwner? ReadOwner(Guid id)
    {
        using var connection = Open();
        using var command = Command(connection, "SELECT owner, workspace FROM translation_requests WHERE id = $id",
            ("$id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1))) : null;
    }

    public TranslationRequest? Read(Guid id, TranslationOwner owner)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT draft, shared, closed, accepted, delivery, generation FROM translation_requests
            WHERE id = $id AND owner = $owner AND workspace = $workspace
            """, ("$id", id), ("$owner", owner.UserId), ("$workspace", owner.WorkspaceId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new(owner, reader.GetInt64(5), Decode<TranslationDraft>(reader, 0),
            reader.IsDBNull(1) ? [] : Decode<ImmutableArray<Guid>>(reader, 1),
            reader.GetBoolean(2), reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : Decode<TranslationDelivery>(reader, 4));
    }

    public bool Save(Guid id, TranslationOwner owner, Guid? previous, TranslationDraft draft) =>
        Mutate(id, owner, previous is null ? """
            INSERT INTO translation_requests (id, owner, workspace, revision, draft)
            VALUES ($id, $owner, $workspace, $revision, $draft) ON CONFLICT DO NOTHING
            """ : """
            UPDATE translation_requests SET revision = $revision, draft = $draft, generation = generation + 1
            WHERE id = $id AND owner = $owner AND workspace = $workspace
                AND revision = $previous AND shared IS NULL AND closed = 0
            """, ("$revision", draft.Revision), ("$draft", JsonSerializer.SerializeToUtf8Bytes(draft)),
            ("$previous", previous));

    public bool Freeze(Guid id, TranslationOwner owner, long generation, ImmutableArray<Guid> shared) =>
        Mutate(id, owner, """
            UPDATE translation_requests SET shared = $shared
            WHERE id = $id AND owner = $owner AND workspace = $workspace
                AND generation = $generation AND shared IS NULL AND closed = 0
            """, ("$generation", generation), ("$shared", JsonSerializer.SerializeToUtf8Bytes(shared)));

    public bool Deliver(Guid id, TranslationOwner owner, TranslationDelivery delivery) =>
        Mutate(id, owner, """
            UPDATE translation_requests SET delivery = $delivery
            WHERE id = $id AND owner = $owner AND workspace = $workspace
                AND shared IS NOT NULL AND delivery IS NULL AND closed = 0
            """, ("$delivery", JsonSerializer.SerializeToUtf8Bytes(delivery)));

    public bool Close(Guid id, TranslationOwner owner, bool accept) =>
        Mutate(id, owner, """
            UPDATE translation_requests SET closed = 1, accepted = $accept
            WHERE id = $id AND owner = $owner AND workspace = $workspace AND accepted = 0
                AND ((closed = 0 AND $accept = 0) OR ($accept = 1 AND delivery IS NOT NULL))
            """, ("$accept", accept));

    private bool Mutate(Guid id, TranslationOwner owner, string sql,
        params (string Name, object? Value)[] values)
    {
        using var connection = Open();
        using var command = Command(connection, sql,
            [("$id", id), ("$owner", owner.UserId), ("$workspace", owner.WorkspaceId), .. values]);
        return command.ExecuteNonQuery() == 1;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql,
        params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value is Guid id ? id.ToString("D") : value ?? DBNull.Value);
        return command;
    }

    private static T Decode<T>(SqliteDataReader reader, int ordinal) =>
        JsonSerializer.Deserialize<T>((byte[])reader.GetValue(ordinal))!;
}
