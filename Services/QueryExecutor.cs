using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace SqlStudio.Services;

public sealed record ResultColumn(string Name, string TypeName);

public sealed class ResultSet
{
    public required IReadOnlyList<ResultColumn> Columns { get; init; }
    public required List<object?[]> Rows { get; init; }
    public bool Truncated { get; set; }

    /// <summary>The batch that produced this set, which result of the batch it was (0 = first) and the database it ran in. Used to work out whether it can be edited.</summary>
    public string? SourceSql { get; init; }
    public int SetIndex { get; init; }
    public string? Database { get; init; }
}

public interface IQuerySink
{
    void Message(string text, bool isError);
    void ResultSetReady(ResultSet set);

    /// <summary>
    /// True when the sink wants rows as they arrive: ResultSetStarted (empty Rows), RowsReady for each chunk, then ResultSetCompleted.
    /// The sink appends the chunks to set.Rows itself, on its own thread. Otherwise ResultSetReady gets the finished set.
    /// </summary>
    bool StreamsRows => false;

    void ResultSetStarted(ResultSet set)
    {
    }

    void RowsReady(ResultSet set, IReadOnlyList<object?[]> chunk)
    {
    }

    void ResultSetCompleted(ResultSet set)
    {
    }

    /// <summary>An execution plan (ShowPlan XML) came back; only called when the run asked for plans.</summary>
    void PlanReady(string xml)
    {
    }
}

/// <summary>Estimated: the server plans each batch without running it. Actual: it runs and also returns the plan it used.</summary>
public enum PlanMode { None, Estimated, Actual }

public sealed record ExecutionSummary(TimeSpan Elapsed, int ResultSets, int Errors, bool Cancelled);

public static class QueryExecutor
{
    public const int DefaultRowLimit = 200_000;
    const int MaxHexBytes = 4096;
    const int FlushRows = 20_000;
    static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(150);

    public static async Task<ExecutionSummary> ExecuteAsync(
        SqlConnection connection, string script, IQuerySink sink, int rowLimit, CancellationToken ct, PlanMode planMode = PlanMode.None)
    {
        var watch = Stopwatch.StartNew();
        var resultSets = 0;
        var errors = 0;
        var cancelled = false;

        void OnInfo(object _, SqlInfoMessageEventArgs e)
        {
            foreach (SqlError err in e.Errors)
                sink.Message(Format(err), err.Class > 10);
        }

        // SET SHOWPLAN_XML must be the only statement of its batch, so it goes on its own, before the script.
        var planSetting = planMode switch { PlanMode.Estimated => "SHOWPLAN_XML", PlanMode.Actual => "STATISTICS XML", _ => null };
        if (planSetting is not null)
            await RunSettingAsync(connection, $"SET {planSetting} ON", ct);

        connection.InfoMessage += OnInfo;
        try
        {
            foreach (var batch in BatchSplitter.Split(script))
            {
                for (var run = 0; run < batch.Repeat && !ct.IsCancellationRequested; run++)
                {
                    try
                    {
                        resultSets += await RunBatchAsync(connection, batch, sink, rowLimit, planMode != PlanMode.None, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                    }
                    catch (SqlException ex) when (ct.IsCancellationRequested && ex.Number == 0)
                    {
                        cancelled = true; // SqlClient reports an attention ack as a SqlException
                    }
                    catch (SqlException ex)
                    {
                        errors++;
                        foreach (SqlError err in ex.Errors)
                            sink.Message(Format(err, batch.StartLine), true);
                    }
                }

                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
            }
        }
        finally
        {
            connection.InfoMessage -= OnInfo;
            if (planSetting is not null)
            {
                try
                {
                    await RunSettingAsync(connection, $"SET {planSetting} OFF", CancellationToken.None);
                }
                catch (SqlException)
                {
                    // The session is gone; there is nothing left to switch off.
                }
            }
        }

        return new ExecutionSummary(watch.Elapsed, resultSets, errors, cancelled);
    }

    static async Task RunSettingAsync(SqlConnection connection, string statement, CancellationToken ct)
    {
        await using var command = new SqlCommand(statement, connection);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The single column SQL Server names this when it returns a plan as a result.</summary>
    const string PlanColumn = "Microsoft SQL Server 2005 XML Showplan";

    static async Task<int> RunBatchAsync(
        SqlConnection connection, SqlBatch batch, IQuerySink sink, int rowLimit, bool plans, CancellationToken ct)
    {
        await using var command = new SqlCommand(batch.Text, connection) { CommandTimeout = 0 };
        // One line per statement, like SSMS. -1 means the statement reports no count (DDL, or SET NOCOUNT ON).
        command.StatementCompleted += (_, e) =>
        {
            if (e.RecordCount >= 0)
                sink.Message($"({e.RecordCount} row{(e.RecordCount == 1 ? "" : "s")} affected)", false);
        };
        // Rows are read synchronously (we are already off the UI thread): an async read per row is several times slower.
        // That makes the token invisible to the reads, so cancelling it cancels the command instead.
        using var cancelRegistration = ct.Register(static c => ((SqlCommand)c!).Cancel(), command);
        var started = Stopwatch.GetTimestamp();
        await using var reader = await command.ExecuteReaderAsync(ct);
        Trace.WriteLine($"[SqlStudio] first result after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:N0} ms (server)");
        var result = ReadResults(command, reader, batch, sink, rowLimit, plans);
        Trace.WriteLine($"[SqlStudio] {result.Rows:N0} rows read in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:N0} ms total");
        return result.Sets;
    }

    static (int Sets, long Rows) ReadResults(
        SqlCommand command, SqlDataReader reader, SqlBatch batch, IQuerySink sink, int rowLimit, bool plans)
    {
        var connection = command.Connection!;
        var count = 0;
        long totalRows = 0;

        do
        {
            if (reader.FieldCount == 0)
                continue; // statements like UPDATE report through RecordsAffected below

            if (plans && reader.FieldCount == 1 && reader.GetName(0) == PlanColumn)
            {
                while (reader.Read())
                    sink.PlanReady(reader.GetValue(0).ToString() ?? "");
                continue; // a plan is shown in the plan tab, not as a grid
            }

            var columns = new ResultColumn[reader.FieldCount];
            for (var i = 0; i < columns.Length; i++)
                columns[i] = new ResultColumn(reader.GetName(i), reader.GetDataTypeName(i));

            var set = new ResultSet
            {
                Columns = columns, Rows = [], SourceSql = batch.Text, SetIndex = count, Database = connection.Database,
            };
            var streaming = sink.StreamsRows;
            if (streaming)
                sink.ResultSetStarted(set);

            // Streaming: rows collect in a chunk that is handed to the sink; otherwise they go straight into the finished set.
            var chunk = streaming ? new List<object?[]>() : set.Rows;
            var shown = 0;
            var truncated = false;
            var buffer = new object?[columns.Length];
            var lastFlush = Stopwatch.GetTimestamp();

            while (reader.Read())
            {
                if (shown >= rowLimit)
                {
                    truncated = true;
                    command.Cancel(); // stop the server streaming rows we will never show
                    break;
                }

                reader.GetValues(buffer!);
                var row = new object?[buffer.Length];
                for (var i = 0; i < row.Length; i++)
                    row[i] = Normalize(buffer[i]);
                chunk.Add(row);
                shown++;

                if (streaming && (chunk.Count >= FlushRows || ((shown & 255) == 0 && Stopwatch.GetElapsedTime(lastFlush) >= FlushInterval)))
                {
                    sink.RowsReady(set, chunk);
                    chunk = new List<object?[]>();
                    lastFlush = Stopwatch.GetTimestamp();
                }
            }

            set.Truncated = truncated;
            if (streaming)
            {
                if (chunk.Count > 0)
                    sink.RowsReady(set, chunk);
                sink.ResultSetCompleted(set);
            }
            else
            {
                sink.ResultSetReady(set);
            }
            totalRows += shown;
            count++;

            if (truncated)
            {
                sink.Message($"Row limit reached: showing the first {rowLimit:N0} rows. Remaining results of this batch were skipped.", true);
                return (count, totalRows);
            }
        } while (reader.NextResult());

        return (count, totalRows);
    }

    static object? Normalize(object? value) => value switch
    {
        null or DBNull => null,
        byte[] bytes => ToHex(bytes),
        _ => value,
    };

    static string ToHex(byte[] bytes)
    {
        var shown = Math.Min(bytes.Length, MaxHexBytes);
        var sb = new StringBuilder(2 + shown * 2 + 1).Append("0x");
        for (var i = 0; i < shown; i++)
            sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
        if (shown < bytes.Length)
            sb.Append('…');
        return sb.ToString();
    }

    static string Format(SqlError e, int? batchStartLine = null)
    {
        if (e.Class <= 10 && e.Number == 0)
            return e.Message; // PRINT output
        var line = e.LineNumber + (batchStartLine ?? 1) - 1;
        return $"Msg {e.Number}, Level {e.Class}, State {e.State}, Line {line}\n{e.Message}";
    }
}
