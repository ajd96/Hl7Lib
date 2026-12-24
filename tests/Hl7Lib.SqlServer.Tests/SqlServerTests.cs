using System.Net;
using System.Net.Sockets;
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
    public void Settings_that_can_never_work_are_refused_at_the_start()
    {
        Action<SqlWriteBackOptions>[] mistakes = [o => o.CommandTimeoutSeconds = -1, o => o.StatusText = null!, o => o.ConnectionString = "Server=db;Sever=db", o => o.Command = " "];
        Assert.All(mistakes, mistake =>
        {
            var options = new SqlWriteBackOptions { ConnectionString = "Server=db", Command = "UPDATE t SET s = @status WHERE id = @id" };
            _ = new SqlServerWriteBack(options);
            mistake(options);
            Assert.ThrowsAny<ArgumentException>(() => new SqlServerWriteBack(options));
        });
        Assert.ThrowsAny<ArgumentException>(() => new SqlServerSource(new() { ConnectionString = "Server=db", Query = "SELECT 1", CommandTimeoutSeconds = -1 }));
    }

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

    [Theory]
    [InlineData("datetime", "2026-12-22T01:02:03.127")]
    [InlineData("smalldatetime", "2026-12-22T01:02:00")]
    [InlineData("date", "2026-12-22")]
    [InlineData("datetime2(7)", "2026-12-22T01:02:03.1234567")]
    [InlineData("datetimeoffset(7)", "2026-12-22T01:02:03.1234567+01:00")]
    public async Task Date_keys_find_their_row_again(string type, string value)
    {
        RequireDatabase();
        await ExecuteAsync($"ALTER TABLE {_table} ADD DateKey {type} NULL");
        await InsertAsync(Adt(1));
        await ExecuteAsync($"UPDATE {_table} SET DateKey = '{value}'");
        var options = new Hl7ProcessingOptions();
        options.ResultHandlers.Add(new SqlServerWriteBack(new() { ConnectionString = ConnectionString!, Command = $"UPDATE {_table} SET Status = @status WHERE DateKey = @id" }));

        var result = await new Hl7Pipeline(options).RunAsync(
            Hl7Source.FromSqlServer(new() { ConnectionString = ConnectionString!, Query = $"SELECT DateKey, MessageText FROM {_table}", IdColumn = "DateKey", ReadAllRowsFirst = true }), Ct);

        Assert.Null(Assert.Single(result.Messages).HandlerError);
        Assert.Equal("Processed", await ScalarAsync($"SELECT Status FROM {_table}"));
    }

    [Fact]
    public async Task Decimal_keys_longer_than_those_of_dotnet_find_their_row_again()
    {
        RequireDatabase();
        await ExecuteAsync($"ALTER TABLE {_table} ADD LongKey decimal(38, 10) NULL");
        await InsertAsync(Adt(1));
        await InsertAsync(Adt(2));
        await ExecuteAsync($"UPDATE {_table} SET LongKey = CASE MessageText WHEN @first THEN 1234567890123456789012345678.0000000001 ELSE -1234567890123456789012345678.0000000001 END", ("@first", Adt(1)));
        var options = new Hl7ProcessingOptions();
        options.ResultHandlers.Add(new SqlServerWriteBack(new() { ConnectionString = ConnectionString!, Command = $"UPDATE {_table} SET Status = @status WHERE LongKey = CONVERT(decimal(38, 10), @id)" }));

        var result = await new Hl7Pipeline(options).RunAsync(
            Hl7Source.FromSqlServer(new() { ConnectionString = ConnectionString!, Query = $"SELECT LongKey, MessageText FROM {_table} ORDER BY MessageId", IdColumn = "LongKey", ReadAllRowsFirst = true }), Ct);

        Assert.Equal(["1234567890123456789012345678.0000000001", "-1234567890123456789012345678.0000000001"], result.Messages.Select(m => m.SourceId));
        Assert.Equal(0, result.HandlerErrorCount);
        Assert.Equal("2", (await QueryAsync($"SELECT Status, COUNT(*) FROM {_table} GROUP BY Status"))["Processed"]);
    }

    [Theory]
    [InlineData("money", "de-DE")]
    [InlineData("smallmoney", "fr-FR")]
    [InlineData("money", "ar-SA")]
    [InlineData("decimal(10,2)", "de-DE")]
    [InlineData("float", "de-DE")]
    public async Task Keys_that_are_numbers_find_their_own_row_in_every_language(string type, string culture)
    {
        RequireDatabase();
        // In German 12.34 is written 12,34, which SQL Server reads as 1234 in a money column: the key of another row.
        await ExecuteAsync($"ALTER TABLE {_table} ADD NumberKey {type} NULL");
        foreach (string key in (string[])["12.34", "1234", "-5.5"])
            await ExecuteAsync($"INSERT INTO {_table} (MessageText, NumberKey) VALUES (@m, {key})", ("@m", key == "12.34" ? Adt(1) : "not HL7"));

        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
        try
        {
            var options = new Hl7ProcessingOptions();
            options.ResultHandlers.Add(new SqlServerWriteBack(new SqlWriteBackOptions
            {
                ConnectionString = ConnectionString!,
                Command = $"UPDATE {_table} SET Status = @status WHERE NumberKey = @id",
            }));
            var source = Hl7Source.FromSqlServer(new SqlSourceOptions { ConnectionString = ConnectionString!, Query = $"SELECT NumberKey, MessageText FROM {_table}", IdColumn = "NumberKey" });
            Assert.All((await new Hl7Pipeline(options).RunAsync(source, Ct)).Messages, m => Assert.Null(m.HandlerError));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }

        var rows = await QueryAsync($"SELECT CAST(CAST(NumberKey AS decimal(10,2)) AS varchar(20)), Status FROM {_table}");
        Assert.Equal(("Processed", "Invalid", "Invalid"), (rows["12.34"], rows["1234.00"], rows["-5.50"]));
    }

    [Fact]
    public async Task Long_float_keys_find_their_own_row()
    {
        RequireDatabase();
        // SQL Server reads .NET's shortest text for the first two as the number next to it.
        double[] keys = [97287391758533400d, -9.99855756759576E+17, 0.1, 1d / 3, 2.5E-9, 0, 123456];
        await ExecuteAsync($"ALTER TABLE {_table} ADD FloatKey float NULL");
        foreach (double key in keys)
            await ExecuteAsync($"INSERT INTO {_table} (MessageText, FloatKey) VALUES (@m, @k)", ("@m", Adt(1)), ("@k", key));

        var options = new Hl7ProcessingOptions();
        options.ResultHandlers.Add(new SqlServerWriteBack(new SqlWriteBackOptions
        {
            ConnectionString = ConnectionString!,
            Command = $"UPDATE {_table} SET Status = @status WHERE FloatKey = @id",
        }));
        var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromSqlServer(new SqlSourceOptions
        {
            ConnectionString = ConnectionString!,
            Query = $"SELECT FloatKey, MessageText FROM {_table}",
            IdColumn = "FloatKey",
        }), Ct);

        Assert.All(result.Messages, m => Assert.Null(m.HandlerError));
        Assert.Equal(keys.Length, result.SucceededCount);
        Assert.Contains("0.1", result.Messages.Select(m => m.SourceId)); // short numbers stay short
        Assert.Contains("123456", result.Messages.Select(m => m.SourceId));
    }

    [Fact]
    public async Task Stopping_early_does_not_fetch_the_rows_that_are_left()
    {
        RequireDatabase();
        // Every row takes a moment to make, so fetching them all would take minutes.
        string query = "SELECT TOP (2000000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS MessageId, " +
                       "REPLICATE(CAST('bad ' AS nvarchar(max)), 1000) AS MessageText FROM sys.all_columns a CROSS JOIN sys.all_columns b";
        var source = Hl7Source.FromSqlServer(new SqlSourceOptions { ConnectionString = ConnectionString!, Query = query });
        var time = System.Diagnostics.Stopwatch.StartNew();

        var result = await new Hl7Pipeline(new() { ContinueOnError = false }).RunAsync(source, Ct);
        Assert.Equal(Hl7MessageStatus.Invalid, Assert.Single(result.Messages).Status);
        await foreach (var row in source.ReadAsync(Ct)) break;

        Assert.True(time.Elapsed < TimeSpan.FromSeconds(10), $"Stopping took {time.Elapsed}.");
    }

    [Fact]
    public async Task Stopping_early_does_not_undo_a_claim()
    {
        RequireDatabase();
        for (int i = 1; i <= 300; i++) await InsertAsync(Adt(i) + new string('x', 2000));
        var source = Hl7Source.FromSqlServer(new SqlSourceOptions
        {
            ConnectionString = ConnectionString!,
            Query = $"UPDATE {_table} SET Status = 'Processing' OUTPUT inserted.MessageId, inserted.MessageText WHERE Status = 'Pending'",
        });
        await foreach (var row in source.ReadAsync(Ct)) break;
        Assert.Equal("300", (await QueryAsync($"SELECT Status, COUNT(*) FROM {_table} GROUP BY Status"))["Processing"]);
    }

    [Fact]
    public async Task Stopping_early_does_not_undo_a_claim_by_a_stored_procedure()
    {
        RequireDatabase();
        for (int i = 1; i <= 300; i++) await InsertAsync(Adt(i) + new string('x', 2000));
        string procedure = _table + "_claim";
        await ExecuteAsync($"""
            CREATE PROCEDURE {procedure} AS
            BEGIN
                SET NOCOUNT ON;
                BEGIN TRANSACTION;
                UPDATE {_table} SET Status = 'Processing' WHERE Status = 'Pending';
                SELECT MessageId, MessageText FROM {_table};
                COMMIT;
            END
            """);
        try
        {
            // SQL Server does not need EXEC for the first statement.
            foreach (string query in (string[])[procedure, $"EXEC {procedure}", $"-- claims\n{procedure}"])
            {
                await ExecuteAsync($"UPDATE {_table} SET Status = 'Pending'");
                var source = Hl7Source.FromSqlServer(new SqlSourceOptions { ConnectionString = ConnectionString!, Query = query });
                await foreach (var row in source.ReadAsync(Ct)) break;
                Assert.Equal("300", (await QueryAsync($"SELECT Status, COUNT(*) FROM {_table} GROUP BY Status"))["Processing"]);
            }
        }
        finally
        {
            await ExecuteAsync($"DROP PROCEDURE {procedure}");
        }
    }

    [Fact]
    public async Task Write_back_that_changes_no_rows_is_reported()
    {
        RequireDatabase();
        await InsertAsync(Adt(1));
        var source = new SqlSourceOptions { ConnectionString = ConnectionString!, Query = $"SELECT MessageId, MessageText FROM {_table}" };

        async Task<int> Run(bool require)
        {
            var options = new Hl7ProcessingOptions();
            options.ResultHandlers.Add(new SqlServerWriteBack(new SqlWriteBackOptions
            {
                ConnectionString = ConnectionString!,
                Command = $"UPDATE {_table} SET Status = @status WHERE MessageId = @id + 1000",
                RequireRowChange = require,
            }));
            return (await new Hl7Pipeline(options).RunAsync(Hl7Source.FromSqlServer(source), cancellationToken: Ct)).HandlerErrorCount;
        }

        Assert.Equal(1, await Run(require: true));
        Assert.Equal(0, await Run(require: false));
    }

    [Fact]
    public async Task Binary_and_date_keys_find_their_row_again()
    {
        RequireDatabase();
        await InsertAsync(Adt(1));
        await ExecuteAsync($"UPDATE {_table} SET ProcessedAt = '2026-12-17T10:15:00.1234567'");

        foreach (var (key, where) in new[]
        {
            ("CONVERT(varbinary(8), CONVERT(bigint, MessageId))", "CONVERT(varbinary(8), CONVERT(bigint, MessageId)) = CONVERT(varbinary(8), @id, 1)"),
            ("ProcessedAt", "ProcessedAt = CONVERT(datetime2, @id)"),
        })
        {
            var options = new Hl7ProcessingOptions();
            options.ResultHandlers.Add(new SqlServerWriteBack(new SqlWriteBackOptions
            {
                ConnectionString = ConnectionString!,
                Command = $"UPDATE {_table} SET Status = @status WHERE {where}",
            }));
            var result = await new Hl7Pipeline(options).RunAsync(Hl7Source.FromSqlServer(new SqlSourceOptions
            {
                ConnectionString = ConnectionString!,
                Query = $"SELECT {key} AS MessageId, MessageText FROM {_table}",
            }), cancellationToken: Ct);
            Assert.Null(result.Messages.Single().HandlerError);
        }
    }

    [Fact]
    public async Task A_source_with_parameter_objects_can_be_read_twice()
    {
        RequireDatabase();
        await InsertAsync(Adt(1));
        var source = Hl7Source.FromSqlServer(new SqlSourceOptions
        {
            ConnectionString = ConnectionString!,
            Query = $"SELECT MessageId, MessageText FROM {_table} WHERE Status = @status",
            Parameters = { ["@status"] = new SqlParameter("@status", System.Data.SqlDbType.NVarChar, 50) { Value = "Pending" } },
        });
        for (int i = 0; i < 2; i++)
            Assert.Equal(1, (await new Hl7Pipeline(new()).RunAsync(source, cancellationToken: Ct)).SucceededCount);
    }

    [Fact]
    public async Task Two_workers_that_claim_rows_never_process_the_same_one()
    {
        RequireDatabase();
        for (int i = 1; i <= 100; i++) await InsertAsync(Adt(i));

        // The claim statement documented on SqlSourceOptions.Query.
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => new Hl7Pipeline(new()).RunAsync(Hl7Source.FromSqlServer(new SqlSourceOptions
        {
            ConnectionString = ConnectionString!,
            ReadAllRowsFirst = true,
            Query = $"UPDATE TOP (500) {_table} WITH (ROWLOCK, READPAST, UPDLOCK) SET Status = 'Processing' " +
                    "OUTPUT inserted.MessageId, inserted.MessageText WHERE Status = 'Pending'",
        }), cancellationToken: Ct)));

        var ids = results.SelectMany(r => r.Messages).Select(m => m.SourceId).ToList();
        Assert.Equal(100, ids.Count);
        Assert.Equal(100, ids.Distinct().Count());
    }

    [Fact]
    public async Task Varbinary_messages_follow_their_character_set()
    {
        RequireDatabase();
        string latin = "MSH|^~\\&|A|B|C|D|2026||ADT^A01|1|P|2.5.1||||||8859/1\rPID|1||1||MÜLLER\r";
        await ExecuteAsync($"INSERT INTO {_table} (MessageBin) VALUES (@b)", ("@b", Encoding.Latin1.GetBytes(latin)));
        await ExecuteAsync($"INSERT INTO {_table} (MessageBin) VALUES (@b)", ("@b", Encoding.Latin1.GetBytes(latin.Replace("8859/1", ""))));

        var result = await new Hl7Pipeline(new()).RunAsync(Hl7Source.FromSqlServer(new SqlSourceOptions
        {
            ConnectionString = ConnectionString!,
            Query = $"SELECT MessageId, MessageBin FROM {_table} ORDER BY MessageId",
            MessageColumn = "MessageBin",
        }), cancellationToken: Ct);

        Assert.Equal("MÜLLER", result.Messages[0].Message!["PID-5"]);
        Assert.Contains("MSH-18", result.Messages[1].Error);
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

    [Theory]
    [InlineData("MessageText")]
    [InlineData("MessageBin")]
    public async Task Messages_of_every_length_are_read_whole_and_the_limit_is_exact(string column)
    {
        RequireDatabase();
        int[] lengths = [1, 8191, 8192, 8193, 65_535, 65_536, 65_537, 73_727, 73_728, 73_729, 300_000]; // around the sizes of the buffers
        var texts = lengths.Select(length => string.Concat(Enumerable.Range(0, length).Select(i => (char)('a' + (i * 7 + i / 1000) % 26)))).ToList();
        foreach (string text in texts)
            await ExecuteAsync($"INSERT INTO {_table} (MessageText, MessageBin) VALUES (@t, @b)", ("@t", text), ("@b", Encoding.ASCII.GetBytes(text)));

        for (int i = 0; i < lengths.Length; i++)
        {
            foreach (int limit in new[] { lengths[i], lengths[i] - 1 })
            {
                var source = Hl7Source.FromSqlServer(new SqlSourceOptions
                {
                    ConnectionString = ConnectionString!,
                    Query = $"SELECT MessageId, {column} FROM {_table} WHERE MessageId = {i + 1}",
                    MessageColumn = column,
                    MaxMessageLength = Math.Max(limit, 1),
                });
                await foreach (var item in source.ReadAsync(Ct)) Assert.Equal(limit == lengths[i] || limit == 0 ? texts[i] : null, item.RawText);
            }
        }
    }

    [Fact]
    public async Task Stopping_while_the_query_starts_is_a_cancellation_not_an_error()
    {
        RequireDatabase();
        await InsertAsync(Adt(1));
        for (int i = 0; i < 20; i++)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var source = Hl7Source.FromSqlServer(new SqlSourceOptions
            {
                ConnectionString = ConnectionString!,
                Query = $"WAITFOR DELAY '00:00:20'; SELECT MessageId, MessageText FROM {_table}",
            });
            stop.CancelAfter(200);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Hl7Pipeline().RunAsync(source, stop.Token));
        }
    }

    [Theory]
    [InlineData("MessageText")]
    [InlineData("MessageBin")]
    public async Task A_connection_lost_in_the_middle_of_a_message_does_not_look_like_a_cancellation(string column)
    {
        RequireDatabase();
        Assert.SkipWhen(new SqlConnectionStringBuilder(ConnectionString).DataSource.Contains('\\'), "Needs a server with a network address: LocalDB and named instances are reached another way.");
        await ExecuteAsync($"INSERT INTO {_table} (MessageText, MessageBin) VALUES (REPLICATE(CONVERT(nvarchar(max), 'x'), 2000000), CONVERT(varbinary(max), REPLICATE(CONVERT(varchar(max), 'x'), 4000000)))");
        for (int kilobytes = 100; kilobytes < 1500; kilobytes += 100)
        {
            await using var proxy = new CuttingProxy(new SqlConnectionStringBuilder(ConnectionString).DataSource, kilobytes * 1024);
            var source = Hl7Source.FromSqlServer(new SqlSourceOptions
            {
                ConnectionString = new SqlConnectionStringBuilder(ConnectionString) { DataSource = proxy.Address, Pooling = false, ConnectRetryCount = 0 }.ToString(),
                Query = $"SELECT MessageId, {column} FROM {_table}",
                MessageColumn = column,
            });
            var error = await Record.ExceptionAsync(() => new Hl7Pipeline().RunAsync(source, Ct));
            Assert.True(error is IOException or SqlException, $"{kilobytes} KB: {error}");
        }
    }

    /// <summary>Passes a connection on to SQL Server and breaks it after the server has sent this many bytes.</summary>
    private sealed class CuttingProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _running;

        public CuttingProxy(string server, int bytes)
        {
            _listener.Start();
            _running = RunAsync(server, bytes);
        }

        public string Address => $"127.0.0.1,{((IPEndPoint)_listener.LocalEndpoint).Port}";

        private async Task RunAsync(string server, int bytes)
        {
            string[] parts = server.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',');
            using var client = await _listener.AcceptTcpClientAsync(Ct);
            using var sql = new TcpClient();
            await sql.ConnectAsync(parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 1433, Ct);
            var requests = client.GetStream().CopyToAsync(sql.GetStream(), Ct);
            byte[] buffer = new byte[4096];
            int read;
            while (bytes > 0 && (read = await sql.GetStream().ReadAsync(buffer, Ct)) > 0)
            {
                await client.GetStream().WriteAsync(buffer.AsMemory(0, read), Ct);
                bytes -= read;
            }
            client.Client.Close(0);
            await requests.ContinueWith(_ => { }, Ct, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        public async ValueTask DisposeAsync()
        {
            await _running;
            _listener.Stop();
        }
    }

    [Fact]
    public async Task A_very_long_key_updates_its_own_row_only()
    {
        RequireDatabase();
        string table = _table + "_k", shorter = new('k', 450), longer = shorter + "-2";
        await ExecuteAsync($"CREATE TABLE {table} (MessageId varchar(900) PRIMARY KEY, MessageText nvarchar(max), Status nvarchar(50))");
        try
        {
            await ExecuteAsync($"INSERT INTO {table} VALUES (@a, '', 'Untouched'), (@b, @t, 'Pending')", ("@a", shorter), ("@b", longer), ("@t", Adt(1)));
            var options = new Hl7ProcessingOptions();
            options.ResultHandlers.Add(new SqlServerWriteBack(new() { ConnectionString = ConnectionString!, Command = $"UPDATE {table} SET Status = @status WHERE MessageId = @id" }));
            var source = Hl7Source.FromSqlServer(new() { ConnectionString = ConnectionString!, Query = $"SELECT MessageId, MessageText FROM {table} WHERE Status = 'Pending'" });

            var result = await new Hl7Pipeline(options).RunAsync(source, Ct);

            Assert.Null(result.Messages.Single().HandlerError);
            Assert.Equal("Untouched", await ScalarAsync($"SELECT Status FROM {table} WHERE LEN(MessageId) = 450"));
            Assert.Equal("Processed", await ScalarAsync($"SELECT Status FROM {table} WHERE LEN(MessageId) > 450"));
        }
        finally
        {
            await ExecuteAsync($"DROP TABLE {table}");
        }
    }

    [Fact]
    public async Task A_message_whose_changes_failed_is_not_stored_as_processed()
    {
        RequireDatabase();
        await InsertAsync(Adt(1));
        var options = new Hl7ProcessingOptions();
        options.ResultHandlers.Add(new SqlServerWriteBack(new() { ConnectionString = ConnectionString!, Command = $"UPDATE {_table} SET Status = @status, Processed = @message WHERE MessageId = @id" }));
        var source = Hl7Source.FromSqlServer(new() { ConnectionString = ConnectionString!, Query = $"SELECT MessageId, MessageText FROM {_table}" });

        await new Hl7Pipeline(options).RunAsync(source, _ => throw new InvalidOperationException(), Ct);

        Assert.Equal("1", await ScalarAsync($"SELECT COUNT(*) FROM {_table} WHERE Status = 'Failed' AND Processed IS NULL"));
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
