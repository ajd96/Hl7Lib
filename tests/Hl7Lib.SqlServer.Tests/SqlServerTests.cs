using System.Text;
using Hl7Lib.Processing;
using Hl7Lib.Sources;
using Microsoft.Data.SqlClient;

namespace Hl7Lib.SqlServer.Tests;

/// <summary>
/// Integration tests against a real SQL Server. Set HL7LIB_SQL_CONNECTION to a connection string for an empty
/// test database (e.g. a Docker container) to run them; otherwise they are skipped.
/// </summary>
public sealed class SqlServerTests : IAsyncLifetime
{
    private static readonly string? ConnectionString = Environment.GetEnvironmentVariable("HL7LIB_SQL_CONNECTION");
    private readonly string _table = $"dbo.Hl7Test_{Guid.NewGuid():N}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Adt(int n) =>
        $"MSH|^~\\&|SENDAPP|SENDFAC|RECVAPP|RECVFAC|20261217101500||ADT^A01|MSG{n:D5}|P|2.5.1\r" +
        $"PID|1||{10000 + n}^^^HOSP^MR||PATIENT^TEST{n}||19800101|F\r";

    public async ValueTask InitializeAsync()
    {
        if (ConnectionString is null) return;
        await ExecuteAsync($"""
            CREATE TABLE {_table} (
                MessageId   int IDENTITY PRIMARY KEY,
                Status      nvarchar(50) NOT NULL DEFAULT 'Pending',
                MessageText nvarchar(max) NULL,
                MessageBin  varbinary(max) NULL,
                Processed   nvarchar(max) NULL,
                Error       nvarchar(max) NULL,
                OutputFile  nvarchar(4000) NULL,
                ProcessedAt datetime2 NULL)
            """);
    }

    public async ValueTask DisposeAsync()
    {
        if (ConnectionString is null) return;
        await ExecuteAsync($"DROP TABLE IF EXISTS {_table}");
    }

    private static void RequireDatabase() =>
        Assert.SkipWhen(ConnectionString is null, "Set HL7LIB_SQL_CONNECTION to run SQL Server integration tests.");

    [Fact]
    public async Task Reads_rows_processes_them_in_parallel_and_writes_back()
    {
        RequireDatabase();
        for (int i = 1; i <= 50; i++) await InsertAsync(Adt(i).Replace("\r", "\r\n")); // databases often store CRLF
        await InsertAsync("not an HL7 message");

        var source = Hl7Source.FromSqlServer(new SqlSourceOptions
        {
            ConnectionString = ConnectionString!,
            Query = $"SELECT MessageId, MessageText FROM {_table} WHERE Status = @status ORDER BY MessageId",
            Parameters = { ["@status"] = "Pending" },
        });

        var options = new Hl7ProcessingOptions { MaxDegreeOfParallelism = 8 };
        options.ResultHandlers.Add(new SqlServerWriteBack(new SqlWriteBackOptions
        {
            ConnectionString = ConnectionString!,
            Command = $"UPDATE {_table} SET Status = @status, Processed = @message, Error = @error, ProcessedAt = @processedAt WHERE MessageId = @id",
        }));

        var result = await new Hl7Pipeline(options).RunAsync(source, m => m["MSH-5"] = "NEWAPP", Ct);

        Assert.Equal(51, result.Total);
        Assert.Equal(50, result.SucceededCount);
        Assert.Equal(0, result.HandlerErrorCount);
        Assert.Equal(Enumerable.Range(1, 51).Select(i => i.ToString()), result.Messages.Select(m => m.SourceId));

        var rows = await QueryAsync($"SELECT Status, COUNT(*) FROM {_table} WHERE ProcessedAt IS NOT NULL GROUP BY Status");
        Assert.Equal("50", rows["Processed"]);
        Assert.Equal("1", rows["Invalid"]);

        string stored = (await ScalarAsync($"SELECT Processed FROM {_table} WHERE MessageId = 1"))!;
        Assert.Equal("NEWAPP", Hl7Message.Parse(stored)["MSH-5"]);
        Assert.DoesNotContain("\n", stored);
    }

    [Fact]
    public async Task Reads_varbinary_columns_and_any_column_order()
    {
        RequireDatabase();
        await ExecuteAsync($"INSERT INTO {_table} (MessageBin) VALUES (@b)", ("@b", Encoding.UTF8.GetBytes(Adt(7))));

        var source = new SqlServerSource(new SqlSourceOptions
        {
            ConnectionString = ConnectionString!,
            Query = $"SELECT MessageBin, MessageId FROM {_table}",
            MessageColumn = "MessageBin",
            ReadAllRowsFirst = true,
        });

        var items = await source.ReadAsync(Ct).ToListAsync(Ct);
        var item = Assert.Single(items);
        Assert.Equal("MSG00007", Hl7Message.Parse(item.RawText!).ControlId);
    }

    [Fact]
    public async Task Missing_columns_give_a_clear_error()
    {
        RequireDatabase();
        var source = new SqlServerSource(new SqlSourceOptions
        {
            ConnectionString = ConnectionString!,
            Query = $"SELECT MessageId FROM {_table}",
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.ReadAsync(Ct).ToListAsync(Ct));
        Assert.Contains("MessageText", ex.Message);
    }

    [Fact]
    public async Task Write_back_can_be_limited_to_some_outcomes()
    {
        RequireDatabase();
        await InsertAsync(Adt(1));
        await InsertAsync("bad");

        var options = new Hl7ProcessingOptions();
        options.ResultHandlers.Add(new SqlServerWriteBack(new SqlWriteBackOptions
        {
            ConnectionString = ConnectionString!,
            Command = $"UPDATE {_table} SET Status = @status WHERE MessageId = @id",
            OnlyFor = [Hl7MessageStatus.Succeeded],
        }));
        var source = Hl7Source.FromSqlServer(new SqlSourceOptions { ConnectionString = ConnectionString!, Query = $"SELECT MessageId, MessageText FROM {_table}" });

        await new Hl7Pipeline(options).RunAsync(source, Ct);

        var rows = await QueryAsync($"SELECT Status, COUNT(*) FROM {_table} GROUP BY Status");
        Assert.Equal("1", rows["Processed"]);
        Assert.Equal("1", rows["Pending"]);
    }

    [Fact]
    public async Task Oversized_messages_fail_individually_without_being_read()
    {
        RequireDatabase();
        await InsertAsync(Adt(1));
        await InsertAsync(Adt(2) + new string('x', 5000));
        await InsertAsync(Adt(3));

        var source = Hl7Source.FromSqlServer(new SqlSourceOptions
        {
            ConnectionString = ConnectionString!,
            Query = $"SELECT MessageId, MessageText FROM {_table} ORDER BY MessageId",
            MaxMessageLength = 1000,
        });
        var result = await new Hl7Pipeline().RunAsync(source, Ct);

        Assert.Equal([Hl7MessageStatus.Succeeded, Hl7MessageStatus.Invalid, Hl7MessageStatus.Succeeded], result.Messages.Select(m => m.Status));
        Assert.Contains("limit", result.Messages[1].Error);
    }

    private Task InsertAsync(string text) =>
        ExecuteAsync($"INSERT INTO {_table} (MessageText) VALUES (@t)", ("@t", text));

    private static async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        foreach (var (n, v) in parameters) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ScalarAsync(string sql)
    {
        await using var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    private static async Task<Dictionary<string, string>> QueryAsync(string sql)
    {
        await using var c = new SqlConnection(ConnectionString);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c);
        await using var r = await cmd.ExecuteReaderAsync();
        var d = new Dictionary<string, string>();
        while (await r.ReadAsync()) d[r.GetString(0)] = r.GetValue(1).ToString()!;
        return d;
    }
}
