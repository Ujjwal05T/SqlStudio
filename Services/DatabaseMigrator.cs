using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Dac;
using SqlStudio.Models;

namespace SqlStudio.Services;

public sealed record MigrationEndpoint(ConnectionProfile Profile, string Database);

public enum TargetState { Missing, Empty, HasObjects }

public interface IDatabaseMigrator
{
    Task<List<string>> ListDatabasesAsync(ConnectionProfile profile, CancellationToken ct);
    Task<TargetState> GetTargetStateAsync(MigrationEndpoint target, CancellationToken ct);
    Task RunAsync(MigrationEndpoint source, MigrationEndpoint target, bool replace, Action<string> log, CancellationToken ct);
}

/// <summary>
/// Copies a database (structure and data) from one server to another by way of a temporary BACPAC file on this computer,
/// so the two servers never need to reach each other. A target that already holds something is only replaced after the
/// whole copy has been imported beside it, so a failed run leaves it as it was.
/// </summary>
public sealed class DatabaseMigrator(ICredentialStore credentials) : IDatabaseMigrator
{
    const int MaxName = 128;

    static readonly HashSet<string> SystemDatabases = new(StringComparer.OrdinalIgnoreCase) { "master", "model", "msdb", "tempdb", "distribution" };

    /// <summary>Why this pair can't be migrated, or null when it can.</summary>
    public static string? Problem(MigrationEndpoint source, MigrationEndpoint target)
    {
        // Company data must not leave through here: those servers have no backup, restore or compare either.
        if (source.Profile.IsManaged || target.Profile.IsManaged)
            return "Company connections can't be migrated.";
        if (string.IsNullOrWhiteSpace(source.Database))
            return "Pick a source database.";
        if (string.IsNullOrWhiteSpace(target.Database))
            return "Pick a target database, or name a new one.";
        if (target.Database.Length > MaxName)
            return $"A database name can be at most {MaxName} characters.";
        if (SystemDatabases.Contains(source.Database) || SystemDatabases.Contains(target.Database))
            return "System databases can't be migrated.";
        if (string.Equals(source.Profile.Server.Trim(), target.Profile.Server.Trim(), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(source.Database, target.Database, StringComparison.OrdinalIgnoreCase))
            return "Source and target are the same database.";
        return null;
    }

    public static string StagingName(string target)
    {
        var suffix = "_migrating_" + Guid.NewGuid().ToString("N")[..8];
        return target[..Math.Min(target.Length, MaxName - suffix.Length)] + suffix;
    }

    public async Task<List<string>> ListDatabasesAsync(ConnectionProfile profile, CancellationToken ct)
    {
        await using var connection = await ServerSession.OpenAsync(profile, credentials, "master", ct);
        return (await CatalogService.ListDatabasesAsync(connection))
            .Where(d => d.IsOnline && !d.IsSystem).Select(d => d.Name).ToList();
    }

    public async Task<TargetState> GetTargetStateAsync(MigrationEndpoint target, CancellationToken ct)
    {
        if (!await ExistsAsync(target.Profile, target.Database, ct))
            return TargetState.Missing;
        await using var connection = await ServerSession.OpenAsync(target.Profile, credentials, target.Database, ct);
        await using var command = new SqlCommand(
            "SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.objects WHERE is_ms_shipped = 0) " +
            "OR EXISTS (SELECT 1 FROM sys.types WHERE is_user_defined = 1) " +
            "OR EXISTS (SELECT 1 FROM sys.schemas WHERE schema_id BETWEEN 5 AND 16383) THEN 1 ELSE 0 END", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1 ? TargetState.HasObjects : TargetState.Empty;
    }

    public async Task RunAsync(MigrationEndpoint source, MigrationEndpoint target, bool replace, Action<string> log, CancellationToken ct)
    {
        if (Problem(source, target) is { } problem)
            throw new InvalidOperationException(problem);

        // Looked up again here: the target may have changed since the screen was filled in.
        var state = await GetTargetStateAsync(target, ct);
        if (state == TargetState.HasObjects && !replace)
            throw new InvalidOperationException($"“{target.Database}” already has objects in it. Run again and confirm replacing it.");

        var folder = Directory.CreateTempSubdirectory("sqlstudio-migrate-"); // readable by this user only
        try
        {
            var file = Path.Combine(folder.FullName, "database.bacpac");
            log($"Exporting {source.Database} from {source.Profile.DisplayName}…");
            var exporter = await ServicesAsync(source, log, ct);
            await DacAsync(() => exporter.ExportBacpac(file, source.Database, cancellationToken: ct), ct);
            log($"Exported {new FileInfo(file).Length / 1024.0 / 1024.0:0.#} MB.");

            var importName = state == TargetState.HasObjects ? StagingName(target.Database) : target.Database;
            log($"Importing into {importName} on {target.Profile.DisplayName}…");
            var importer = await ServicesAsync(target with { Database = importName }, log, ct);
            try
            {
                await DacAsync(() =>
                {
                    using var package = BacPackage.Load(file);
                    importer.ImportBacpac(package, importName, ct);
                }, ct);
            }
            catch
            {
                if (state == TargetState.Empty)
                    log($"{target.Database} may now be partly filled. Running again will offer to replace it.");
                else
                    await TryDropAsync(target.Profile, importName, log); // this run created it
                throw;
            }

            if (state == TargetState.HasObjects)
                await SwapAsync(target, importName, log, ct);
        }
        finally
        {
            try { folder.Delete(recursive: true); }
            catch (Exception ex) { log($"Could not delete the temporary copy in {folder.FullName}: {ex.Message}"); }
        }
    }

    async Task<DacServices> ServicesAsync(MigrationEndpoint endpoint, Action<string> log, CancellationToken ct)
    {
        var services = new DacServices(await ServerSession.ConnectionStringAsync(endpoint.Profile, credentials, endpoint.Database, ct));
        services.Message += (_, e) => log(e.Message.ToString());
        return services;
    }

    // DacFx is synchronous, and may wrap a cancellation in its own exception type.
    static async Task DacAsync(Action work, CancellationToken ct)
    {
        try
        {
            await Task.Run(work, ct);
        }
        catch (DacServicesException ex)
        {
            ct.ThrowIfCancellationRequested();
            var details = string.Join(Environment.NewLine, ex.Messages.Select(m => m.ToString()).Append(ex.InnerException?.Message));
            throw new InvalidOperationException($"{ex.Message}{Environment.NewLine}{details}".TrimEnd(), ex);
        }
    }

    /// <summary>Drops the old target and gives the imported copy its name. Not cancellable once started.</summary>
    async Task SwapAsync(MigrationEndpoint target, string staging, Action<string> log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        log($"Replacing {target.Database}…");
        try
        {
            await DropAsync(target.Profile, target.Database);
        }
        catch
        {
            await TryDropAsync(target.Profile, staging, log);
            throw;
        }

        try
        {
            await using var connection = await ServerSession.OpenAsync(target.Profile, credentials, "master");
            var azure = await IsAzureSqlAsync(connection);
            if (!azure)
                await ExecuteAsync(connection, $"ALTER DATABASE {SqlText.Quote(staging)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;");
            await ExecuteAsync(connection, $"ALTER DATABASE {SqlText.Quote(staging)} MODIFY NAME = {SqlText.Quote(target.Database)};");
            if (!azure)
                await ExecuteAsync(connection, $"ALTER DATABASE {SqlText.Quote(target.Database)} SET MULTI_USER;");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"The old {target.Database} was removed, but the new copy could not be renamed. Your data is in “{staging}”: rename it by hand. {ex.Message}", ex);
        }
    }

    async Task<bool> ExistsAsync(ConnectionProfile profile, string database, CancellationToken ct)
    {
        await using var connection = await ServerSession.OpenAsync(profile, credentials, "master", ct);
        return await CatalogService.DatabaseExistsAsync(connection, database);
    }

    async Task DropAsync(ConnectionProfile profile, string database)
    {
        await using var connection = await ServerSession.OpenAsync(profile, credentials, "master");
        var azure = await IsAzureSqlAsync(connection); // Azure SQL has no SINGLE_USER
        if (!azure)
            await ExecuteAsync(connection, $"ALTER DATABASE {SqlText.Quote(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;");
        try
        {
            await ExecuteAsync(connection, $"DROP DATABASE {SqlText.Quote(database)};");
        }
        catch when (!azure)
        {
            await ExecuteAsync(connection, $"ALTER DATABASE {SqlText.Quote(database)} SET MULTI_USER;");
            throw;
        }
    }

    /// <summary>Removes a half-made database this run created; a failure here is only reported.</summary>
    async Task TryDropAsync(ConnectionProfile profile, string database, Action<string> log)
    {
        try
        {
            if (await ExistsAsync(profile, database, CancellationToken.None))
                await DropAsync(profile, database);
        }
        catch (Exception ex)
        {
            log($"Could not remove the unfinished database {database}: {ex.Message}");
        }
    }

    static async Task<bool> IsAzureSqlAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)", connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 5;
    }

    static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync();
    }
}
