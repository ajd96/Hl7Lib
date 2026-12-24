using System.Data;
using System.Text.RegularExpressions;
using Hl7Lib.Processing;
using Hl7Lib.Sources;
using Microsoft.Data.SqlClient;

namespace Hl7Lib.SqlServer;

/// <summary>Settings for updating SQL Server after each message is processed.</summary>
public sealed class SqlWriteBackOptions
{
    public required string ConnectionString { get; set; }

    /// <summary>
    /// The statement run for each message. It can use these parameters:
    /// <list type="bullet">
    /// <item><c>@id</c>: the row key read by <see cref="SqlServerSource"/>, as text. For a binary key it is
    /// <c>0x0A1B...</c>, so compare with <c>CONVERT(varbinary(8), @id, 1)</c>.</item>
    /// <item><c>@status</c>: see <see cref="StatusText"/>.</item>
    /// <item><c>@message</c>: the processed HL7 text (NULL if it could not be parsed, or your
    /// changes to it were not completed: the original is never stored as the processed message).</item>
    /// <item><c>@error</c>: the error description, or NULL.</item>
    /// <item><c>@outputFile</c>: the file written, or NULL.</item>
    /// <item><c>@processedAt</c>: the UTC time.</item>
    /// </list>
    /// For example:
    /// <c>UPDATE dbo.Hl7Messages SET Status = @status, ProcessedAt = @processedAt, Error = @error WHERE MessageId = @id</c>.
    /// </summary>
    public required string Command { get; set; }

    public int CommandTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Report a handler error when the statement changes no rows, which usually means the WHERE clause did not find the row
    /// and the message would be processed again next time. Default true. Turn it off if updating nothing is normal. It
    /// cannot be checked when the statement hides row counts (<c>SET NOCOUNT ON</c>, as in many stored procedures).
    /// </summary>
    public bool RequireRowChange { get; set; } = true;

    /// <summary>
    /// The <c>@status</c> value for each outcome. Default: Processed, Skipped, Invalid, Quarantined, Failed.
    /// </summary>
    public Func<Hl7MessageStatus, string> StatusText { get; set; } = status => status switch
    {
        Hl7MessageStatus.Succeeded => "Processed",
        _ => status.ToString(),
    };

    /// <summary>Only update rows for these outcomes. Default: every outcome.</summary>
    public HashSet<Hl7MessageStatus>? OnlyFor { get; set; }
}

/// <summary>
/// Updates a SQL Server row after each message completes (e.g. marks it Processed or Failed, or stores the
/// modified message). Add it to <see cref="Hl7ProcessingOptions.ResultHandlers"/>. It is thread-safe: each call
/// uses its own pooled connection.
/// </summary>
public sealed partial class SqlServerWriteBack : IHl7ResultHandler
{
    private readonly SqlWriteBackOptions _options;
    private readonly HashSet<string> _usedParameters;

    public SqlServerWriteBack(SqlWriteBackOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Command);
        // Found now rather than after the first files have been written and sent.
        ArgumentOutOfRangeException.ThrowIfNegative(options.CommandTimeoutSeconds);
        ArgumentNullException.ThrowIfNull(options.StatusText);
        _ = new SqlConnectionStringBuilder(options.ConnectionString);
        _options = options;
        _usedParameters = ParameterRegex().Matches(options.Command).Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"@(\w+)")]
    private static partial Regex ParameterRegex();

    public async ValueTask OnMessageCompletedAsync(Hl7MessageResult result, Hl7Message? message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_options.OnlyFor is { } only && !only.Contains(result.Status)) return;

        var connection = new SqlConnection(_options.ConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var command = new SqlCommand(_options.Command, connection) { CommandTimeout = _options.CommandTimeoutSeconds };
            await using (command.ConfigureAwait(false))
            {
                Add(command, "id", SqlDbType.NVarChar, 450, result.SourceId);
                Add(command, "status", SqlDbType.NVarChar, 50, _options.StatusText(result.Status));
                Add(command, "message", SqlDbType.NVarChar, -1, message?.ToString());
                Add(command, "error", SqlDbType.NVarChar, -1, result.Error ?? result.HandlerError);
                Add(command, "outputFile", SqlDbType.NVarChar, 4000, result.OutputFile);
                if (_usedParameters.Contains("processedAt"))
                    command.Parameters.Add(new SqlParameter("@processedAt", SqlDbType.DateTime2) { Value = DateTime.UtcNow });

                int rows = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (rows == 0 && _options.RequireRowChange)
                    throw new InvalidOperationException($"The write-back for '{Hl7SourceItem.OneLine(result.SourceId)}' changed no rows. Check the WHERE clause.");
            }
        }
    }

    /// <summary>A longer value would be cut to the size without any error, and a shortened key could match another row.</summary>
    private static int SizeFor(string? value, int usual) => usual < 0 || value is null || value.Length <= usual ? usual : value.Length <= 4000 ? 4000 : -1;

    private void Add(SqlCommand command, string name, SqlDbType type, int size, string? value)
    {
        if (!_usedParameters.Contains(name)) return;
        command.Parameters.Add(new SqlParameter("@" + name, type, SizeFor(value, size)) { Value = (object?)value ?? DBNull.Value });
    }
}

/// <summary>Adds <c>Hl7Source.FromSqlServer(...)</c>.</summary>
public static class Hl7SqlSourceExtensions
{
    extension(Hl7Source)
    {
        /// <summary>Reads messages from SQL Server, one row per message.</summary>
        public static IHl7Source FromSqlServer(SqlSourceOptions options) => new SqlServerSource(options);
    }
}
