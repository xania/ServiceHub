using Microsoft.Data.Sqlite;

namespace ServiceHub.Assignments;

internal sealed partial class AssignmentStore
{
    private const string ProviderSchema = """
        CREATE TABLE subscriptions (
            provider_id TEXT NOT NULL,
            type_id TEXT NOT NULL,
            PRIMARY KEY (type_id, provider_id)
        );
        CREATE TABLE publication_notices (
            assignment_id TEXT NOT NULL,
            provider_id TEXT NOT NULL,
            PRIMARY KEY (assignment_id, provider_id)
        );
        CREATE INDEX publication_notices_recipient ON publication_notices(provider_id);
        CREATE TABLE interests (
            assignment_id TEXT NOT NULL,
            provider_id TEXT NOT NULL,
            contact TEXT,
            PRIMARY KEY (assignment_id, provider_id)
        );
        CREATE TABLE awards (
            assignment_id TEXT PRIMARY KEY NOT NULL,
            provider_id TEXT NOT NULL,
            share_source INTEGER NOT NULL,
            share_attachment INTEGER NOT NULL,
            owner_contact TEXT,
            provider_contact TEXT
        );
        """;

    public PublicationTransaction BeginPublication()
    {
        var connection = Open();
        try
        {
            return new(connection, connection.BeginTransaction(deferred: false));
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal sealed class PublicationTransaction(SqliteConnection connection, SqliteTransaction transaction)
        : IDisposable
    {
        public bool EnsureSourceDraft(Guid id, Guid workspace, Guid owner, CreateAssignmentDraft draft, bool exactSummary)
        {
            using var command = Command(connection, """
                INSERT INTO assignments (id, workspace_id, owner_id, type_id, title, description, source_ref, attachment_ref)
                VALUES ($id, $workspace, $owner, $type, $title, $description, $source, $attachment)
                ON CONFLICT DO NOTHING;
                SELECT 1 FROM assignments WHERE id = $id AND workspace_id = $workspace AND owner_id = $owner
                    AND type_id = $type AND source_ref IS $source AND attachment_ref IS $attachment AND ($exact = 0 OR (title = $title AND description = $description));
                """, ("$id", id), ("$workspace", workspace), ("$owner", owner), ("$type", draft.AssignmentTypeId),
                ("$title", draft.Title), ("$description", draft.Description), ("$source", draft.SourceReference),
                ("$attachment", draft.AttachmentReference), ("$exact", exactSummary ? 1 : 0));
            command.Transaction = transaction;
            return command.ExecuteScalar() is not null;
        }

        public AssignmentResult Publish(Guid workspace, Guid owner, Guid id, DiscoverySummary summary) =>
            AssignmentStore.Publish(transaction, workspace, owner, id, summary);

        public AssignmentSourceContext? Source(Guid workspace, Guid type, Guid assignment) =>
            AssignmentStore.Source(connection, transaction, workspace, type, assignment);

        public IReadOnlyList<Guid> Subscribers(Guid type) =>
            ReadIds(connection, "SELECT provider_id FROM subscriptions WHERE type_id = $type",
                [("$type", type)], transaction);

        public void AddNotices(Guid assignment, IReadOnlyList<Guid> providers)
        {
            using var command = Command(connection, """
                INSERT INTO publication_notices VALUES ($id, $provider)
                ON CONFLICT DO NOTHING
                """, ("$id", assignment));
            command.Transaction = transaction;
            var recipient = command.Parameters.Add("$provider", SqliteType.Text);
            foreach (var provider in providers)
            {
                recipient.Value = provider.ToString("D");
                command.ExecuteNonQuery();
            }
        }

        public void Commit() => transaction.Commit();

        public void Dispose()
        {
            transaction.Dispose();
            connection.Dispose();
        }
    }

    public void SetSubscription(Guid provider, Guid type, bool subscribe)
    {
        using var connection = Open();
        using var command = Command(connection, subscribe
            ? "INSERT INTO subscriptions VALUES ($provider, $type) ON CONFLICT DO NOTHING"
            : "DELETE FROM subscriptions WHERE provider_id = $provider AND type_id = $type",
            ("$provider", provider), ("$type", type));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<Guid> Subscriptions(Guid provider)
    {
        using var connection = Open();
        return ReadIds(connection, "SELECT type_id FROM subscriptions WHERE provider_id = $provider",
            [("$provider", provider)]);
    }

    public AssignmentSourceContext? Source(Guid workspace, Guid type, Guid assignment)
    {
        using var connection = Open();
        return Source(connection, null, workspace, type, assignment);
    }

    private static AssignmentSourceContext? Source(SqliteConnection connection, SqliteTransaction? transaction,
        Guid workspace, Guid type, Guid assignment)
    {
        using var command = Command(connection, """
            SELECT owner_id, attachment_ref FROM assignments
            WHERE id = $id AND workspace_id = $workspace AND type_id = $type AND state = 1
            """, ("$id", assignment), ("$workspace", workspace), ("$type", type));
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(assignment, type, workspace, ReadId(reader, 0),
            reader.IsDBNull(1) ? null : reader.GetString(1)) : null;
    }

    public Guid? OpenType(Guid workspace, Guid assignment, Guid? owner = null)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT type_id FROM assignments
            WHERE id = $id AND workspace_id = $workspace AND state = 1
                AND ($owner IS NULL OR owner_id = $owner)
                AND NOT EXISTS (SELECT 1 FROM awards WHERE assignment_id = $id)
            """, ("$id", assignment), ("$workspace", workspace), ("$owner", owner));
        return command.ExecuteScalar() is string type ? Guid.Parse(type) : null;
    }

    public bool AddInterest(Guid workspace, Guid assignment, Guid provider, string? contact)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO interests (assignment_id, provider_id, contact)
            SELECT a.id, s.provider_id, $contact
            FROM assignments a JOIN subscriptions s ON s.type_id = a.type_id
            WHERE a.id = $id AND a.workspace_id = $workspace AND a.state = 1
                AND s.provider_id = $provider AND a.owner_id <> $provider
                AND NOT EXISTS (SELECT 1 FROM awards WHERE assignment_id = a.id)
            ON CONFLICT DO NOTHING
            """, ("$id", assignment), ("$workspace", workspace), ("$provider", provider), ("$contact", contact));
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<Guid> Interested(Guid workspace, Guid assignment, Guid owner)
    {
        using var connection = Open();
        return ReadIds(connection, """
            SELECT i.provider_id FROM interests i
            JOIN assignments a ON a.id = i.assignment_id
            JOIN subscriptions s ON s.type_id = a.type_id AND s.provider_id = i.provider_id
            WHERE a.id = $id AND a.workspace_id = $workspace AND a.owner_id = $owner AND a.state = 1
                AND NOT EXISTS (SELECT 1 FROM awards WHERE assignment_id = a.id)
            ORDER BY i.provider_id
            """, [("$id", assignment), ("$workspace", workspace), ("$owner", owner)]);
    }

    public bool Award(Guid workspace, Guid assignment, Guid owner, AssignmentAward award)
    {
        using var connection = Open();
        using var command = Command(connection, """
            INSERT INTO awards (assignment_id, provider_id, share_source, share_attachment,
                owner_contact, provider_contact)
            SELECT a.id, i.provider_id, $source, $attachment, $contact, i.contact
            FROM assignments a
            JOIN interests i ON i.assignment_id = a.id
            JOIN subscriptions s ON s.provider_id = i.provider_id AND s.type_id = a.type_id
            WHERE a.id = $id AND a.workspace_id = $workspace AND a.owner_id = $owner AND a.state = 1
                AND i.provider_id = $provider
                AND ($source = 0 OR a.source_ref IS NOT NULL)
                AND ($attachment = 0 OR a.attachment_ref IS NOT NULL)
            ON CONFLICT DO NOTHING
            """, ("$id", assignment), ("$workspace", workspace), ("$owner", owner),
            ("$provider", award.ProviderId), ("$source", award.ShareSource),
            ("$attachment", award.ShareAttachment), ("$contact", award.SharedContact));
        return command.ExecuteNonQuery() == 1;
    }

    public IReadOnlyList<AssignmentNotice> Inbox(Guid workspace, Guid user)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT a.id, a.type_id, 0 FROM publication_notices n
            JOIN assignments a ON a.id = n.assignment_id
            JOIN subscriptions s ON s.type_id = a.type_id AND s.provider_id = n.provider_id
            WHERE a.workspace_id = $workspace AND a.state = 1 AND n.provider_id = $user
                AND NOT EXISTS (SELECT 1 FROM awards WHERE assignment_id = a.id)
            UNION ALL
            SELECT a.id, a.type_id, CASE WHEN w.provider_id = $user THEN 1 ELSE 2 END
            FROM awards w JOIN assignments a ON a.id = w.assignment_id
            WHERE a.workspace_id = $workspace AND $user IN (w.provider_id, a.owner_id)
            ORDER BY 1, 3
            """, ("$workspace", workspace), ("$user", user));
        using var reader = command.ExecuteReader();
        var notices = new List<AssignmentNotice>();
        while (reader.Read())
            notices.Add(new(ReadId(reader, 0), ReadId(reader, 1), (AssignmentNoticeKind)reader.GetInt32(2)));
        return notices;
    }

    public AssignmentResourceGrant? Resource(Guid workspace, Guid assignment, Guid provider, AssignmentResource resource)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT a.type_id, a.owner_id,
                CASE WHEN $source = 1 AND w.share_source = 1 THEN a.source_ref
                     WHEN $source = 0 AND w.share_attachment = 1 THEN a.attachment_ref END
            FROM awards w JOIN assignments a ON a.id = w.assignment_id
            WHERE a.id = $id AND a.workspace_id = $workspace AND w.provider_id = $provider
            """, ("$id", assignment), ("$workspace", workspace), ("$provider", provider),
            ("$source", resource == AssignmentResource.Source));
        using var reader = command.ExecuteReader();
        return reader.Read() && !reader.IsDBNull(2)
            ? new(assignment, ReadId(reader, 0), workspace, ReadId(reader, 1), provider, resource, reader.GetString(2))
            : null;
    }

    public bool RevokeResources(Guid workspace, Guid assignment, Guid owner)
    {
        using var connection = Open();
        using var command = Command(connection, """
            UPDATE awards SET share_source = 0, share_attachment = 0
            WHERE assignment_id = $id AND EXISTS (
                SELECT 1 FROM assignments WHERE id = $id AND workspace_id = $workspace AND owner_id = $owner
            )
            """, ("$id", assignment), ("$workspace", workspace), ("$owner", owner));
        return command.ExecuteNonQuery() == 1;
    }

    public (Guid Type, Guid Provider, string? Contact)? Handoff(Guid workspace, Guid assignment, Guid user)
    {
        using var connection = Open();
        using var command = Command(connection, """
            SELECT a.type_id, w.provider_id,
                CASE WHEN a.owner_id = $user THEN w.provider_contact ELSE w.owner_contact END
            FROM awards w JOIN assignments a ON a.id = w.assignment_id
            WHERE a.id = $id AND a.workspace_id = $workspace AND $user IN (a.owner_id, w.provider_id)
            """, ("$id", assignment), ("$workspace", workspace), ("$user", user));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (ReadId(reader, 0), ReadId(reader, 1), reader.IsDBNull(2) ? null : reader.GetString(2))
            : null;
    }

    private static IReadOnlyList<Guid> ReadIds(SqliteConnection connection, string sql,
        (string Name, object? Value)[] parameters, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, sql, parameters);
        command.Transaction = transaction;
        using var reader = command.ExecuteReader();
        var ids = new List<Guid>();
        while (reader.Read())
            ids.Add(ReadId(reader, 0));
        return ids;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value is Guid id ? id.ToString("D") : value ?? DBNull.Value);
        return command;
    }
}
