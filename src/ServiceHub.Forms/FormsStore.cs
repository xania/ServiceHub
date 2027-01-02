using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ServiceHub.Forms;

internal sealed partial class FormsStore(string databasePath)
{
    public const long SchemaVersion = 52002;

    public void RequireSchema()
    {
        using var connection = Open(SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        if (!Equals(command.ExecuteScalar(), SchemaVersion))
            throw new InvalidDataException("Expected the Forms schema.");

        command.CommandText = """
            SELECT id, title, description, terms, active, version, assignment_eligible FROM templates LIMIT 0;
            SELECT id, template_id, version, owner_id, workspace_id, label, reference, vehicle_input FROM instances LIMIT 0;
            """;
        using var rows = command.ExecuteReader();
        rows.NextResult();
    }

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using var connection = Open(SqliteOpenMode.ReadWriteCreate);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        var version = command.ExecuteScalar();
        if (Equals(version, SchemaVersion))
        {
            InstallPublicationRevisions(command);
            transaction.Commit();
            return;
        }
        if (Equals(version, 0L))
        {
            command.CommandText = "SELECT count(*) FROM sqlite_schema";
            if (!Equals(command.ExecuteScalar(), 0L))
                throw new InvalidOperationException("Expected a dedicated Forms database.");

            command.CommandText = """
                CREATE TABLE templates (
                    id TEXT PRIMARY KEY NOT NULL,
                    title TEXT NOT NULL,
                    description TEXT NOT NULL,
                    terms TEXT NOT NULL,
                    active INTEGER NOT NULL CHECK (active IN (0, 1)),
                    version INTEGER NOT NULL CHECK (version > 0),
                    assignment_eligible INTEGER NOT NULL CHECK (assignment_eligible IN (0, 1))
                );
                CREATE TABLE instances (
                    id TEXT PRIMARY KEY NOT NULL,
                    template_id TEXT NOT NULL REFERENCES templates(id),
                    version INTEGER NOT NULL CHECK (version > 0),
                    owner_id TEXT NOT NULL,
                    workspace_id TEXT NOT NULL,
                    label TEXT NOT NULL,
                    reference TEXT NOT NULL
                );
                CREATE INDEX instances_owner ON instances(owner_id, workspace_id);
                """;
            command.ExecuteNonQuery();
        }
        else if (!Equals(version, 52001L))
            throw new InvalidOperationException("Expected a dedicated Forms database.");

        var vehicle = VehicleTemplate.Entry;
        command.CommandText = $"""
            ALTER TABLE instances ADD COLUMN vehicle_input TEXT;
            INSERT INTO templates(id, title, description, terms, active, version, assignment_eligible)
            VALUES ($id, $title, $description, $terms, 1, $version, 0);
            PRAGMA user_version = {SchemaVersion};
            """;
        command.Parameters.AddWithValue("$id", vehicle.Id.ToString("D"));
        command.Parameters.AddWithValue("$title", vehicle.Title);
        command.Parameters.AddWithValue("$description", vehicle.Description);
        command.Parameters.AddWithValue("$terms", vehicle.Terms);
        command.Parameters.AddWithValue("$version", vehicle.Version);
        command.ExecuteNonQuery();
        command.Parameters.Clear();
        InstallPublicationRevisions(command);
        transaction.Commit();
    }

    private static void InstallPublicationRevisions(SqliteCommand command)
    {
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS publication_revisions (
                instance_id TEXT PRIMARY KEY REFERENCES instances(id) ON DELETE CASCADE,
                publication_id TEXT NOT NULL UNIQUE,
                revision TEXT NOT NULL
            );
            INSERT OR IGNORE INTO publication_revisions
            SELECT id, lower(hex(randomblob(16))), lower(hex(randomblob(16))) FROM instances
            WHERE template_id = '{FormsPublication.SyntheticTemplateId:D}';
            CREATE TRIGGER IF NOT EXISTS initial_form_revision AFTER INSERT ON instances
            WHEN NEW.template_id = '{FormsPublication.SyntheticTemplateId:D}'
            BEGIN
                INSERT INTO publication_revisions VALUES
                    (NEW.id, lower(hex(randomblob(16))), lower(hex(randomblob(16))));
            END;
            CREATE TRIGGER IF NOT EXISTS revise_form AFTER UPDATE OF label, reference ON instances
            WHEN NEW.template_id = '{FormsPublication.SyntheticTemplateId:D}'
                AND (OLD.label <> NEW.label OR OLD.reference <> NEW.reference)
            BEGIN
                UPDATE publication_revisions SET revision = lower(hex(randomblob(16))) WHERE instance_id = NEW.id;
            END;
            CREATE TRIGGER IF NOT EXISTS revise_template AFTER UPDATE OF active, version, assignment_eligible ON templates
            WHEN NEW.id = '{FormsPublication.SyntheticTemplateId:D}'
                AND (OLD.active <> NEW.active OR OLD.version <> NEW.version OR OLD.assignment_eligible <> NEW.assignment_eligible)
            BEGIN
                UPDATE publication_revisions SET revision = lower(hex(randomblob(16)))
                WHERE instance_id IN (SELECT id FROM instances WHERE template_id = NEW.id);
            END;
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open(SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = mode, ForeignKeys = true, Pooling = false
        }.ToString());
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

    public List<CatalogEntry> Catalog(bool includeDisabled, Guid? id = null)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, description, terms, active, version, assignment_eligible
            FROM templates WHERE (active = 1 OR $admin = 1) AND ($id IS NULL OR id = $id)
            ORDER BY title, id
            """;
        command.Parameters.AddWithValue("$admin", includeDisabled);
        command.Parameters.AddWithValue("$id", (object?)id?.ToString("D") ?? DBNull.Value);
        using var rows = command.ExecuteReader();
        var entries = new List<CatalogEntry>();
        while (rows.Read())
            entries.Add(new(Guid.Parse(rows.GetString(0)), rows.GetString(1), rows.GetString(2),
                rows.GetString(3), rows.GetBoolean(4), rows.GetInt32(5), rows.GetBoolean(6)));
        return entries;
    }

    public bool WriteTemplate(CatalogEntry entry, bool create)
    {
        if (entry.Id == VehicleTemplate.Id)
            return false;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = create
            ? """
                INSERT INTO templates(id, title, description, terms, active, version, assignment_eligible)
                VALUES ($id, $title, $description, $terms, $active, $version, $eligible)
                """
            : """
                UPDATE templates SET title = $title, description = $description, terms = $terms,
                    active = $active, version = $version, assignment_eligible = $eligible WHERE id = $id
                """;
        command.Parameters.AddWithValue("$id", entry.Id.ToString("D"));
        command.Parameters.AddWithValue("$title", entry.Title);
        command.Parameters.AddWithValue("$description", entry.Description);
        command.Parameters.AddWithValue("$terms", entry.Terms);
        command.Parameters.AddWithValue("$active", entry.Active);
        command.Parameters.AddWithValue("$version", entry.Version);
        command.Parameters.AddWithValue("$eligible", entry.AssignmentEligible);
        return command.ExecuteNonQuery() == 1;
    }

    public Guid? Create(Owner owner, Guid templateId, int version, PrivateInput input)
    {
        var id = Guid.NewGuid();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO instances(id, template_id, version, owner_id, workspace_id, label, reference, vehicle_input)
            SELECT $id, id, version, $owner, $workspace, $label, $reference, $vehicleInput FROM templates
            WHERE id = $template AND active = 1 AND version = $version AND id <> $id
                AND (id = $vehicleTemplate) = ($vehicleInput IS NOT NULL)
            """;
        BindOwner(command, owner);
        BindInput(command, input);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$template", templateId.ToString("D"));
        command.Parameters.AddWithValue("$version", version);
        return command.ExecuteNonQuery() == 1 ? id : null;
    }

    public List<FormSummary> ListOwned(Owner owner)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.id, t.title, i.label FROM instances i JOIN templates t ON t.id = i.template_id
            WHERE i.owner_id = $owner AND i.workspace_id = $workspace ORDER BY t.title, i.id
            """;
        BindOwner(command, owner);
        using var rows = command.ExecuteReader();
        var forms = new List<FormSummary>();
        while (rows.Read())
            forms.Add(new(Guid.Parse(rows.GetString(0)), rows.GetString(1), rows.GetString(2)));
        return forms;
    }

    public PrivateForm? FindOwned(Owner owner, Guid id)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.id, i.template_id, i.version, t.title, i.label, i.reference, i.vehicle_input
            FROM instances i JOIN templates t ON t.id = i.template_id
            WHERE i.owner_id = $owner AND i.workspace_id = $workspace AND i.id = $id
            """;
        BindOwner(command, owner);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        using var rows = command.ExecuteReader();
        return rows.Read()
            ? new(id, Guid.Parse(rows.GetString(1)), rows.GetInt32(2), rows.GetString(3),
                rows.IsDBNull(6)
                    ? new(new(rows.GetString(4), rows.GetString(5)), null)
                    : new(null, JsonSerializer.Deserialize<VehicleInput>(rows.GetString(6))))
            : null;
    }

    public bool Save(Owner owner, Guid id, PrivateInput input)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE instances SET label = $label, reference = $reference, vehicle_input = $vehicleInput
            WHERE id = $id AND owner_id = $owner AND workspace_id = $workspace
                AND (template_id = $vehicleTemplate) = ($vehicleInput IS NOT NULL)
            """;
        BindOwner(command, owner);
        BindInput(command, input);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        return command.ExecuteNonQuery() == 1;
    }

    private static void BindOwner(SqliteCommand command, Owner owner)
    {
        command.Parameters.AddWithValue("$owner", owner.UserId.ToString("D"));
        command.Parameters.AddWithValue("$workspace", owner.WorkspaceId.ToString("D"));
    }

    private static void BindInput(SqliteCommand command, PrivateInput input)
    {
        command.Parameters.AddWithValue("$label", input.Sample?.Label ?? "");
        command.Parameters.AddWithValue("$reference", input.Sample?.Reference ?? "");
        command.Parameters.AddWithValue("$vehicleTemplate", VehicleTemplate.Id.ToString("D"));
        command.Parameters.AddWithValue("$vehicleInput", input.Vehicle is { } vehicle
            ? JsonSerializer.Serialize(vehicle) : DBNull.Value);
    }
}
