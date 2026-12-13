using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Diagnostics;
using System.Data;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace CarShow.Controllers;

[ApiController]
[Authorize(Roles = "Admin")]
[Route("api/admin/telegram/scan-lab/query")]
public sealed class ScanLabQueryController(IConfiguration configuration) : ControllerBase
{
    public sealed record QueryRequest(string Sql);
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static bool IsReadOnlyQuery(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > 50000) return false;
        var parser = new TSql160Parser(true);
        var fragment = parser.Parse(new StringReader(sql), out var errors);
        if (errors.Count != 0 || fragment is not TSqlScript script || script.Batches.Count != 1 ||
            script.Batches[0].Statements.Count != 1 || script.Batches[0].Statements[0] is not SelectStatement select || select.Into != null)
            return false;
        return true;
    }

    [HttpPost]
    public async Task<IActionResult> Execute(QueryRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Sql))
            return BadRequest(new { message = "SQL must not be empty." });

        if (!IsReadOnlyQuery(request.Sql))
            return BadRequest(new { message = "Only a single read-only SELECT query is allowed." });

        var connectionString = configuration.GetConnectionString("ScanLabReadOnly");
        if (string.Equals(connectionString, configuration.GetConnectionString("CarShow"), StringComparison.Ordinal))
            return StatusCode(503, new { message = "A dedicated read-only database connection is required." });
        if (string.IsNullOrWhiteSpace(connectionString))
            return StatusCode(503, new { message = "Read-only database connection is not configured. No query was executed." });

        if (!await Gate.WaitAsync(0, cancellationToken))
            return StatusCode(429, new { message = "Another query is running." });

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var token = deadline.Token;
            var watch = Stopwatch.StartNew();
            var builder = new SqlConnectionStringBuilder(connectionString) { Pooling = false };
            await using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(token);

            await using var command = connection.CreateCommand();
            command.CommandText = request.Sql;
            command.CommandTimeout = 10;
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleResult, token);
            if (reader.FieldCount > 100) return BadRequest(new { message = "Too many result columns." });
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            var rows = new List<string[]>();
            const int limit = 10000;
            var truncated = false;
            var remainingCharacters = 2_000_000;
            while (await reader.ReadAsync(token))
            {
                if (rows.Count == limit) { truncated = true; break; }
                var row = new string[columns.Length];
                for (var i = 0; i < row.Length; i++)
                {
                    var value = reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
                    row[i] = value is { Length: > 4000 } ? value[..4000] : value;
                }
                remainingCharacters -= row.Sum(value => value?.Length ?? 0);
                if (remainingCharacters < 0) { truncated = true; break; }
                rows.Add(row);
            }
            return Ok(new { columns, rows, rowCount = rows.Count, truncated, elapsedMs = watch.ElapsedMilliseconds });
        }
        catch (SqlException ex) { return BadRequest(new { message = "Query execution failed.", number = ex.Number }); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return StatusCode(408, new { message = "Query time limit exceeded." }); }
        finally { Gate.Release(); }
    }
}
