using System.Diagnostics;
using System.Globalization;
using Npgsql;
using SqlStudio.Models;
using SqlStudio.Services.Completion;

namespace SqlStudio.Services;

/// <summary>Everything PostgreSQL: connect, list databases, run a script. None of the SQL Server tools apply to it.</summary>
public static class PostgresDb
{
    public const int DefaultPort = 5432;

    public static string BuildConnectionString(ConnectionProfile profile, string? password, string? database = null)
    {
        var (host, port) = SplitAddress(profile.Server.Trim());
        var name = database ?? profile.DefaultDatabase;
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Database = string.IsNullOrWhiteSpace(name) ? "postgres" : name,
            ApplicationName = "SqlStudio",
            Timeout = 15,
            CommandTimeout = 0,
            Pooling = false, // each query tab owns one session, so temp tables and transactions behave as in psql
            SslMode = !profile.Encrypt ? SslMode.Prefer : profile.TrustServerCertificate ? SslMode.Require : SslMode.VerifyFull,
        };
        if (profile.Username.Length > 0)
            builder.Username = profile.Username;
        if (!string.IsNullOrEmpty(password))
            builder.Password = password;
        return builder.ConnectionString;
    }

    /// <summary>"host", "host:port", "host,port" or "[v6]:port". A bare IPv6 address has no port.</summary>
    static (string Host, int Port) SplitAddress(string server)
    {
        var at = server.LastIndexOfAny([':', ',']);
        if (at > 0 && int.TryParse(server[(at + 1)..], out var port) &&
            (server[at] == ',' || server[at - 1] == ']' || server.IndexOf(':') == at))
            return (server[..at].Trim('[', ']', ' '), port);
        return (server.Trim('[', ']'), DefaultPort);
    }

    public static async Task<NpgsqlConnection> OpenAsync(
        ConnectionProfile profile, ICredentialStore credentials, string? database, CancellationToken ct = default)
    {
        DirectConnectionGate.Require(profile, credentials); // before anything else: no password lookup, no connection attempt
        var password = await Task.Run(() => credentials.Get(profile.Id), ct); // none saved is fine: the server may not ask
        return await OpenAsync(BuildConnectionString(profile, password, database), ct);
    }

    public static async Task<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken ct = default)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public static async Task<List<string>> ListDatabasesAsync(ConnectionProfile profile, ICredentialStore credentials, CancellationToken ct)
    {
        await using var connection = await OpenAsync(profile, credentials, null, ct);
        await using var command = new NpgsqlCommand(
            "SELECT datname FROM pg_database WHERE datallowconn AND NOT datistemplate ORDER BY datname", connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var names = new List<string>();
        while (await reader.ReadAsync(ct))
            names.Add(reader.GetString(0));
        return names;
    }

    /// <summary>Tables or views outside PostgreSQL's own schemas.</summary>
    public static async Task<List<SchemaObject>> ListObjectsAsync(
        ConnectionProfile profile, ICredentialStore credentials, string database, ObjectKind kind)
    {
        // Relation kinds come from this fixed list, never from user input.
        var kinds = kind == ObjectKind.View ? "'v', 'm'" : "'r', 'p', 'f'";
        await using var connection = await OpenAsync(profile, credentials, database);
        await using var command = new NpgsqlCommand(
            "SELECT n.nspname, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace " +
            $"WHERE c.relkind IN ({kinds}) AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_' " +
            "ORDER BY n.nspname, c.relname", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var objects = new List<SchemaObject>();
        while (await reader.ReadAsync())
            objects.Add(new SchemaObject(reader.GetString(0), reader.GetString(1)));
        return objects;
    }

    public static async Task<List<ColumnInfo>> ListColumnsAsync(
        ConnectionProfile profile, ICredentialStore credentials, string database, SchemaObject obj)
    {
        await using var connection = await OpenAsync(profile, credentials, database);
        await using var command = new NpgsqlCommand(
            "SELECT a.attname, format_type(a.atttypid, a.atttypmod), NOT a.attnotnull FROM pg_attribute a " +
            "JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace " +
            "WHERE n.nspname = @schema AND c.relname = @name AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum", connection);
        command.Parameters.AddWithValue("schema", obj.Schema);
        command.Parameters.AddWithValue("name", obj.Name);
        await using var reader = await command.ExecuteReaderAsync();
        var columns = new List<ColumnInfo>();
        while (await reader.ReadAsync())
            columns.Add(new ColumnInfo(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
        return columns;
    }

    /// <summary>What autocomplete offers: every schema, table and view of one database.</summary>
    public static async Task<DbObjects> ListSchemaAsync(ConnectionProfile profile, ICredentialStore credentials, string database)
    {
        var tables = (await ListObjectsAsync(profile, credentials, database, ObjectKind.Table)).Select(o => new DbObject(o.Schema, o.Name, "U"));
        var views = (await ListObjectsAsync(profile, credentials, database, ObjectKind.View)).Select(o => new DbObject(o.Schema, o.Name, "V"));
        var all = tables.Concat(views).ToList();
        return new DbObjects(all.Select(o => o.Schema).Distinct().ToList(), all);
    }

    public static string SelectTop(SchemaObject obj)
    {
        static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
        return $"SELECT *\nFROM {Quote(obj.Schema)}.{Quote(obj.Name)}\nLIMIT 1000;";
    }

    /// <summary>
    /// Runs the script as one request, as psql -c does: the server treats several statements as one transaction unless the
    /// script says otherwise. Call off the UI thread.
    /// </summary>
    public static async Task<ExecutionSummary> ExecuteAsync(
        NpgsqlConnection connection, string script, IQuerySink sink, int rowLimit, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var sets = 0;
        var errors = 0;
        var cancelled = false;

        void OnNotice(object _, NpgsqlNoticeEventArgs e) => sink.Message($"{e.Notice.Severity}: {e.Notice.MessageText}", false);
        connection.Notice += OnNotice;
        try
        {
            // Every value comes back as PostgreSQL writes it, so types .NET can't hold never fail.
            await using var command = new NpgsqlCommand(script, connection) { AllResultTypesAreUnknown = true, CommandTimeout = 0 };
            await using var reader = await command.ExecuteReaderAsync(ct);
            do
            {
                if (reader.FieldCount == 0)
                    continue;

                var columns = new ResultColumn[reader.FieldCount];
                for (var i = 0; i < columns.Length; i++)
                    columns[i] = new ResultColumn(reader.GetName(i), reader.GetDataTypeName(i));

                // No SourceSql: that is what keeps the grid from offering to edit.
                var set = new ResultSet { Columns = columns, Rows = [], SetIndex = sets, Database = connection.Database };
                while (await reader.ReadAsync(ct))
                {
                    // Not cancelled at the limit: that would roll back what earlier statements in this run did.
                    if (set.Rows.Count >= rowLimit)
                    {
                        set.Truncated = true;
                        break;
                    }

                    var row = new object?[columns.Length];
                    for (var i = 0; i < row.Length; i++)
                        row[i] = reader.IsDBNull(i) ? null : Convert(reader.GetString(i), columns[i].TypeName);
                    set.Rows.Add(row);
                }

                sink.ResultSetReady(set);
                sets++;
                if (set.Truncated)
                    sink.Message($"Row limit reached: showing the first {rowLimit:N0} rows.", true);
            } while (await reader.NextResultAsync(ct));

            if (reader.RecordsAffected >= 0)
                sink.Message($"({reader.RecordsAffected} row{(reader.RecordsAffected == 1 ? "" : "s")} affected)", false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (PostgresException ex) when (ct.IsCancellationRequested && ex.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            cancelled = true;
        }
        catch (PostgresException ex)
        {
            errors++;
            sink.Message(Format(ex, script), true);
        }
        catch (NpgsqlException ex)
        {
            errors++;
            sink.Message(ex.Message, true);
        }
        finally
        {
            connection.Notice -= OnNotice;
        }

        return new ExecutionSummary(watch.Elapsed, sets, errors, cancelled);
    }

    /// <summary>Numbers and booleans become real values so the grid can sort them; anything else stays as text.</summary>
    static object Convert(string text, string type)
    {
        const NumberStyles number = NumberStyles.Float;
        var invariant = CultureInfo.InvariantCulture;
        return type switch
        {
            "smallint" or "integer" when int.TryParse(text, number, invariant, out var i) => i,
            "bigint" when long.TryParse(text, number, invariant, out var l) => l,
            "real" or "double precision" when double.TryParse(text, number, invariant, out var d) => d,
            "boolean" => text == "t",
            _ when type.StartsWith("numeric", StringComparison.Ordinal) && decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, invariant, out var m) => m,
            _ => text,
        };
    }

    static string Format(PostgresException e, string script)
    {
        var text = $"{e.Severity} {e.SqlState}: {e.MessageText}";
        if (e.Position > 0)
        {
            var line = script.Take(Math.Min(e.Position - 1, script.Length)).Count(c => c == '\n') + 1;
            text += $"\nLine {line}";
        }
        if (!string.IsNullOrEmpty(e.Detail))
            text += $"\nDetail: {e.Detail}";
        if (!string.IsNullOrEmpty(e.Hint))
            text += $"\nHint: {e.Hint}";
        return text;
    }
}
