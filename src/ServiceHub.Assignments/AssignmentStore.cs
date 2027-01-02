using Microsoft.Data.Sqlite;

namespace ServiceHub.Assignments;

internal sealed partial class AssignmentStore
{
    private const long DraftSchemaVersion = 25001;
    private const long SchemaVersion = 27001;
    private readonly string connectionString;

    public AssignmentStore(string directory)
    {
        var path = AssignmentModule.DatabasePath(directory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString();

        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        var version = command.ExecuteScalar();
        if (!Equals(version, SchemaVersion) && !Equals(version, DraftSchemaVersion))
        {
            command.CommandText = "SELECT count(*) FROM sqlite_schema";
            if (!Equals(version, 0L) || !Equals(command.ExecuteScalar(), 0L))
                throw new InvalidOperationException("Expected a dedicated Assignments database.");

            command.CommandText = """
                CREATE TABLE assignments (
                    id TEXT PRIMARY KEY NOT NULL,
                    workspace_id TEXT NOT NULL,
                    owner_id TEXT NOT NULL,
                    type_id TEXT NOT NULL,
                    title TEXT NOT NULL,
                    description TEXT NOT NULL,
                    source_ref TEXT,
                    attachment_ref TEXT,
                    state INTEGER NOT NULL DEFAULT 0 CHECK (state IN (0, 1, 2)),
                    public_title TEXT,
                    public_summary TEXT,
                    CHECK (
                        (state = 1 AND public_title IS NOT NULL AND public_summary IS NOT NULL) OR
                        (state IN (0, 2) AND public_title IS NULL AND public_summary IS NULL)
                    )
                );
                CREATE INDEX assignments_owner ON assignments(workspace_id, owner_id);
                CREATE INDEX assignments_discovery ON assignments(workspace_id, state);

                """;
            command.ExecuteNonQuery();
        }
        if (!Equals(version, SchemaVersion))
        {
            command.CommandText = $"{ProviderSchema}\nPRAGMA user_version = {SchemaVersion};";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void Insert(Guid id, Guid workspace, Guid owner, CreateAssignmentDraft draft)
    {
        using var connection = Open();
        using var command = ScopedCommand(connection, workspace, owner, id);
        command.CommandText = """
            INSERT INTO assignments (id, workspace_id, owner_id, type_id, title, description, source_ref, attachment_ref)
            VALUES ($id, $workspace, $owner, $type, $title, $description, $source, $attachment)
            """;
        command.Parameters.AddWithValue("$type", draft.AssignmentTypeId.ToString("D"));
        command.Parameters.AddWithValue("$title", draft.Title);
        command.Parameters.AddWithValue("$description", draft.Description);
        command.Parameters.AddWithValue("$source", (object?)draft.SourceReference ?? DBNull.Value);
        command.Parameters.AddWithValue("$attachment", (object?)draft.AttachmentReference ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static AssignmentResult Publish(SqliteTransaction transaction, Guid workspace, Guid owner, Guid id,
        DiscoverySummary summary)
    {
        using var command = ScopedCommand(transaction.Connection!, workspace, owner, id);
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE assignments SET state = 1, public_title = $title, public_summary = $summary
            WHERE workspace_id = $workspace AND owner_id = $owner AND id = $id AND state = 0
            RETURNING type_id
            """;
        command.Parameters.AddWithValue("$title", summary.Title);
        command.Parameters.AddWithValue("$summary", summary.Summary);
        var type = (string?)command.ExecuteScalar();
        var result = type is null
            ? ExistingState(command, AssignmentState.Published, id)
            : new(AssignmentOutcome.Success, id, new(id, Guid.Parse(type), summary.Title, summary.Summary));
        return result;
    }

    public AssignmentResult Withdraw(Guid workspace, Guid owner, Guid id)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = ScopedCommand(connection, workspace, owner, id);
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE assignments SET state = 2, public_title = NULL, public_summary = NULL
            WHERE workspace_id = $workspace AND owner_id = $owner AND id = $id AND state = 1
                AND NOT EXISTS (SELECT 1 FROM awards WHERE assignment_id = $id)
            """;
        var result = command.ExecuteNonQuery() == 1
            ? new(AssignmentOutcome.Success, id)
            : ExistingState(command, AssignmentState.Withdrawn, id);
        transaction.Commit();
        return result;
    }

    public IReadOnlyList<OwnerAssignment> ListOwned(Guid workspace, Guid owner)
    {
        using var connection = Open();
        using var command = ScopedCommand(connection, workspace, owner);
        command.CommandText = """
            SELECT id, type_id, title, description, state, source_ref IS NOT NULL, attachment_ref IS NOT NULL,
                EXISTS (SELECT 1 FROM awards WHERE assignment_id = assignments.id)
            FROM assignments
            WHERE workspace_id = $workspace AND owner_id = $owner ORDER BY id
            """;
        using var reader = command.ExecuteReader();
        var assignments = new List<OwnerAssignment>();
        while (reader.Read())
            assignments.Add(new(ReadId(reader, 0), ReadId(reader, 1), reader.GetString(2),
                reader.GetString(3), reader.GetBoolean(7) ? AssignmentState.Awarded : (AssignmentState)reader.GetInt32(4),
                reader.GetBoolean(5), reader.GetBoolean(6)));
        return assignments;
    }

    public IReadOnlyList<AssignmentListing> ListPublished(Guid workspace, Guid provider)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, type_id, public_title, public_summary FROM assignments
            WHERE workspace_id = $workspace AND state = 1
                AND EXISTS (SELECT 1 FROM subscriptions s
                    WHERE s.type_id = assignments.type_id AND s.provider_id = $provider)
                AND NOT EXISTS (SELECT 1 FROM awards WHERE assignment_id = assignments.id)
            ORDER BY id
            """;
        command.Parameters.AddWithValue("$workspace", workspace.ToString("D"));
        command.Parameters.AddWithValue("$provider", provider.ToString("D"));
        using var reader = command.ExecuteReader();
        var listings = new List<AssignmentListing>();
        while (reader.Read())
            listings.Add(new(ReadId(reader, 0), ReadId(reader, 1), reader.GetString(2), reader.GetString(3)));
        return listings;
    }

    private static AssignmentResult ExistingState(SqliteCommand command, AssignmentState idempotentState, Guid id)
    {
        command.CommandText = """
            SELECT state FROM assignments
            WHERE workspace_id = $workspace AND owner_id = $owner AND id = $id
            """;
        return command.ExecuteScalar() switch
        {
            null => new(AssignmentOutcome.NotFound),
            long state when state == (long)idempotentState => new(AssignmentOutcome.Success, id),
            _ => new(AssignmentOutcome.Conflict)
        };
    }

    private static Guid ReadId(SqliteDataReader reader, int ordinal) => Guid.Parse(reader.GetString(ordinal));

    private static SqliteCommand ScopedCommand(SqliteConnection connection, Guid workspace, Guid owner, Guid? id = null)
    {
        var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$workspace", workspace.ToString("D"));
        command.Parameters.AddWithValue("$owner", owner.ToString("D"));
        if (id is Guid assignmentId)
            command.Parameters.AddWithValue("$id", assignmentId.ToString("D"));
        return command;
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
}
