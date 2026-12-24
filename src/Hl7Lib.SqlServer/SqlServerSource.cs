using System.Buffers;
using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Hl7Lib.Sources;
using Microsoft.Data.SqlClient;

namespace Hl7Lib.SqlServer;

/// <summary>Where to read HL7 messages from in SQL Server.</summary>
public sealed class SqlSourceOptions
{
    /// <summary>
    /// For example <c>Server=sql01;Database=Hl7;Integrated Security=true;Encrypt=true</c> (Windows authentication),
    /// or a SQL login / Microsoft Entra ID connection string. Load it from configuration, not source code.
    /// </summary>
    public required string ConnectionString { get; set; }

    /// <summary>
    /// A SELECT returning one row per message, e.g.
    /// <c>SELECT MessageId, MessageText FROM dbo.Hl7Messages WHERE Status = @status ORDER BY MessageId</c>.
    /// Put values in <see cref="Parameters"/>; never build the query by joining user input into the text.
    /// <para>
    /// A plain SELECT does not reserve rows: if two workers can run at once, both read the same ones. Claim them instead,
    /// with <see cref="ReadAllRowsFirst"/> set so the claim is committed before processing starts:
    /// <c>UPDATE TOP (500) dbo.Hl7Messages WITH (ROWLOCK, READPAST, UPDLOCK) SET Status = 'Processing'
    /// OUTPUT inserted.MessageId, inserted.MessageText WHERE Status = 'Pending'</c>.
    /// Rows left as Processing by a crashed worker need resetting by your own process.
    /// </para>
    /// </summary>
    public required string Query { get; set; }

    /// <summary>Query parameters, e.g. <c>["@status"] = "Pending"</c>. A <see cref="SqlParameter"/> value is used as-is.</summary>
    public Dictionary<string, object?> Parameters { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The column holding each row's key, used for results, file names and write-back. Default: <c>MessageId</c>.</summary>
    public string IdColumn { get; set; } = "MessageId";

    /// <summary>The column holding the HL7 text (<c>nvarchar</c>, <c>varchar</c>, <c>text</c> or UTF-8 <c>varbinary</c>). Default: <c>MessageText</c>.</summary>
    public string MessageColumn { get; set; } = "MessageText";

    public int CommandTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Read every row before processing starts, closing the query first. Use this when write-back updates the
    /// same table and you see blocking. Default false: rows are streamed one at a time so memory stays low.
    /// </summary>
    public bool ReadAllRowsFirst { get; set; }

    /// <summary>
    /// The longest message read, in characters (bytes for <c>varbinary</c>). Default 100 million. A longer value is
    /// not read into memory; the row is reported as failed and the run carries on.
    /// </summary>
    public long MaxMessageLength { get; set; } = Hl7Source.DefaultMaxInputBytes;

    /// <summary>
    /// The text encoding of <c>varbinary</c> message columns. Default null: the character set in each message's MSH-18
    /// (UTF-8 if it has none). A message that is not valid in it is reported as failed.
    /// </summary>
    public Encoding? BinaryEncoding { get; set; }
}

/// <summary>
/// Reads HL7 messages from SQL Server, one row per message. Rows are streamed, so large tables do not fill memory.
/// </summary>
public sealed partial class SqlServerSource : IHl7Source
{
    private readonly SqlSourceOptions _options;

    public SqlServerSource(SqlSourceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Query);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.IdColumn);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.MessageColumn);
        ArgumentOutOfRangeException.ThrowIfNegative(options.CommandTimeoutSeconds);
        _options = options;
    }

    public async IAsyncEnumerable<Hl7SourceItem> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_options.ReadAllRowsFirst)
        {
            var rows = new List<Hl7SourceItem>();
            await foreach (var row in ReadRowsAsync(cancellationToken).ConfigureAwait(false)) rows.Add(row);
            foreach (var row in rows) yield return row;
            yield break;
        }

        await foreach (var row in ReadRowsAsync(cancellationToken).ConfigureAwait(false))
            yield return row;
    }

    private async IAsyncEnumerable<Hl7SourceItem> ReadRowsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var connection = new SqlConnection(_options.ConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            var command = new SqlCommand(_options.Query, connection) { CommandTimeout = _options.CommandTimeoutSeconds };
            await using (command.ConfigureAwait(false))
            {
                foreach (var (name, value) in _options.Parameters)
                {
                    if (value is SqlParameter p) command.Parameters.Add((SqlParameter)((ICloneable)p).Clone()); // a parameter object can only be used once
                    else command.Parameters.AddWithValue(name.StartsWith('@') ? name : "@" + name, value ?? DBNull.Value);
                }

                // SequentialAccess streams large nvarchar(max) values instead of buffering whole rows;
                // columns must then be read in ordinal order.
                var reader = await ExecuteAsync(command, ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    bool finished = false;
                    try
                    {
                        int idOrdinal = GetOrdinal(reader, _options.IdColumn);
                        int msgOrdinal = GetOrdinal(reader, _options.MessageColumn);
                        bool binary = reader.GetFieldType(msgOrdinal) == typeof(byte[]);

                        while (await ReadRowAsync(reader, idOrdinal, msgOrdinal, binary, ct).ConfigureAwait(false) is { } row)
                            yield return row;
                        finished = true;
                    }
                    finally
                    {
                        // When the run stops early, closing the reader would first fetch every row that is left, which can take hours.
                        // Cancelling a statement that claims its rows would undo the claim, so unless it is certain that the query only
                        // reads, it is run to the end.
                        if (!finished && OnlyReads(_options.Query)) command.Cancel();
                    }
                }
            }
        }
    }

    private static bool OnlyReads(string query) => ReadingStart().IsMatch(query) && !ChangesData().IsMatch(query);

    // Without EXEC, a stored procedure can only be called at the start.
    [GeneratedRegex(@"^\s*(SELECT|WITH|DECLARE|SET)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReadingStart();

    [GeneratedRegex(@"\b(INSERT|UPDATE|DELETE|MERGE|EXEC|EXECUTE|RECEIVE|TRUNCATE|TRAN|TRANSACTION|COMMIT)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChangesData();

    private static async Task<SqlDataReader> ExecuteAsync(SqlCommand command, CancellationToken ct)
    {
        try
        {
            return await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
        }
        catch (SqlException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct); // SqlClient reports a cancelled query as "a severe error occurred"
        }
    }

    /// <summary>Reads the next row, or returns null after the last one.</summary>
    private async Task<Hl7SourceItem?> ReadRowAsync(SqlDataReader reader, int idOrdinal, int msgOrdinal, bool binary, CancellationToken ct)
    {
        try
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
            string id;
            string? text, error;
            if (idOrdinal < msgOrdinal)
            {
                id = await ReadIdAsync(reader, idOrdinal, ct).ConfigureAwait(false);
                (text, error) = await ReadMessageAsync(reader, msgOrdinal, binary, ct).ConfigureAwait(false);
            }
            else
            {
                (text, error) = await ReadMessageAsync(reader, msgOrdinal, binary, ct).ConfigureAwait(false);
                id = await ReadIdAsync(reader, idOrdinal, ct).ConfigureAwait(false);
            }
            return text is null ? new Hl7SourceItem(id, null) { ReadError = error } : new Hl7SourceItem(id, text);
        }
        catch (Exception ex) when (ct.IsCancellationRequested || ex is OperationCanceledException or InvalidOperationException or NotSupportedException)
        {
            ct.ThrowIfCancellationRequested(); // SqlClient can report a cancelled read as another error
            // SqlClient's own errors when the connection drops or stalls inside a value, such as "a task was canceled",
            // which would look as if the caller had stopped the run.
            throw new IOException("The connection to SQL Server was lost, or timed out, while a row was being read.", ex);
        }
    }

    private static int GetOrdinal(SqlDataReader reader, string column)
    {
        try
        {
            return reader.GetOrdinal(column);
        }
        catch (IndexOutOfRangeException)
        {
            throw new InvalidOperationException($"The query does not return a column named '{column}'.");
        }
    }

    private static async Task<string> ReadIdAsync(SqlDataReader reader, int ordinal, CancellationToken ct) =>
        await reader.IsDBNullAsync(ordinal, ct).ConfigureAwait(false)
            ? string.Empty
            : reader.GetFieldType(ordinal) == typeof(decimal) ? FormatNumber(reader.GetSqlValue(ordinal))
            : FormatId(reader.GetValue(ordinal), reader.GetDataTypeName(ordinal));

    /// <summary>
    /// A decimal, numeric, money or smallmoney key. .NET's own decimal holds 28 digits, SQL Server's 38. The text of a money value
    /// follows the computer's language: 12,34 in German, which SQL Server reads as 1234, the key of another row.
    /// </summary>
    private static string FormatNumber(object value) =>
        value is SqlMoney money ? money.Value.ToString(CultureInfo.InvariantCulture) : value.ToString()!;

    /// <summary>
    /// Text that identifies the row exactly: dates keep full precision, and binary keys become <c>0x0A1B...</c>. The older
    /// <c>datetime</c> types only accept text with up to three decimals, which is all the precision they have.
    /// </summary>
    internal static string FormatId(object value, string sqlType) => value switch
    {
        DateTime date when sqlType is "datetime" or "smalldatetime" => date.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture),
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        DateTime or DateTimeOffset => ((IFormattable)value).ToString("O", CultureInfo.InvariantCulture),
        double number => FormatFloat(number),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    /// <summary>
    /// A float key. SQL Server doesn't always read back .NET's shortest text for a number: about 1 in 200 with 16 digits, and some
    /// with an exponent, come out as the number next to it. It does with all 17 digits.
    /// </summary>
    private static string FormatFloat(double value)
    {
        string text = value.ToString("G15", CultureInfo.InvariantCulture);
        return !text.Contains('E', StringComparison.Ordinal) && double.Parse(text, CultureInfo.InvariantCulture).Equals(value)
            ? text : value.ToString("G17", CultureInfo.InvariantCulture);
    }

    /// <summary>Reads the message column; the text is null when it could not be read.</summary>
    private async Task<(string? Text, string? Error)> ReadMessageAsync(SqlDataReader reader, int ordinal, bool binary, CancellationToken ct)
    {
        if (await reader.IsDBNullAsync(ordinal, ct).ConfigureAwait(false)) return (string.Empty, null);
        if (binary)
        {
            using var stream = reader.GetStream(ordinal);
            if (await SafeRead.ReadBoundedAsync(stream, _options.MaxMessageLength, ct).ConfigureAwait(false) is not { } bytes) return (null, TooLong());
            try
            {
                return (Hl7Charset.Decode(bytes.Span, _options.BinaryEncoding), null);
            }
            catch (Hl7ParseException ex)
            {
                return (null, ex.Message);
            }
        }
        using var textReader = reader.GetTextReader(ordinal);
        string? text = await ReadBoundedAsync(textReader, _options.MaxMessageLength, ct).ConfigureAwait(false);
        return text is null ? (null, TooLong()) : (text, null);

        string TooLong() => $"The message is longer than the {_options.MaxMessageLength:N0}-character limit.";
    }

    private static async Task<string?> ReadBoundedAsync(TextReader reader, long maxChars, CancellationToken ct)
    {
        // Most messages fit in the first, small buffer. Only longer ones are put together in a StringBuilder.
        StringBuilder? longer = null;
        char[] buffer = ArrayPool<char>.Shared.Rent(8 * 1024);
        int length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    (longer ??= new StringBuilder()).Append(buffer);
                    length = 0;
                    if (buffer.Length < 64 * 1024)
                    {
                        ArrayPool<char>.Shared.Return(buffer, clearArray: true);
                        buffer = [];
                        buffer = ArrayPool<char>.Shared.Rent(64 * 1024);
                    }
                }
                int read = await reader.ReadAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
                if (read == 0) return longer is null ? new string(buffer, 0, length) : longer.Append(buffer, 0, length).ToString();
                length += read;
                if ((longer?.Length ?? 0) + (long)length > maxChars) return null;
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer, clearArray: true); // it held patient data, and others will use it
        }
    }
}
