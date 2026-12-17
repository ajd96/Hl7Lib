// Measures what parallelism gains for typical workloads.
//   dotnet run -c Release --project benchmarks/Hl7Lib.Benchmarks             (full BenchmarkDotNet run)
//   dotnet run -c Release --project benchmarks/Hl7Lib.Benchmarks -- --quick  (quick stopwatch table)
using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Hl7Lib;
using Hl7Lib.Output;
using Hl7Lib.Processing;
using Hl7Lib.Sources;

if (args.Contains("--quick"))
{
    await QuickRun.RunAsync();
    return;
}
BenchmarkRunner.Run<PipelineBenchmarks>(args: args);

public enum Workload
{
    /// <summary>Parse, edit a few fields, keep in memory: pure CPU.</summary>
    InMemoryEdit,

    /// <summary>Parse, edit, write one .hl7 file per message to local disk.</summary>
    WriteFiles,

    /// <summary>Parse, edit with a simulated 2 ms database lookup per message, keep in memory.</summary>
    SlowLookup,
}

[MemoryDiagnoser]
public class PipelineBenchmarks
{
    private List<string> _messages = [];
    private string _outDir = "";

    [Params(500, 5000)]
    public int Messages { get; set; }

    [Params(1, 4, 16)]
    public int Parallelism { get; set; }

    [Params(Workload.InMemoryEdit, Workload.WriteFiles, Workload.SlowLookup)]
    public Workload Workload { get; set; }

    [GlobalSetup]
    public void Setup() => _messages = Workloads.Generate(Messages);

    [IterationSetup]
    public void IterationSetup() => _outDir = Workloads.NewOutputDir();

    [IterationCleanup]
    public void IterationCleanup() => Workloads.Cleanup(_outDir);

    [Benchmark]
    public Task<Hl7ProcessingResult> Run() => Workloads.RunAsync(_messages, Parallelism, Workload, _outDir);
}

public static class Workloads
{
    public static List<string> Generate(int count) => Enumerable.Range(1, count).Select(n =>
        $"MSH|^~\\&|PAS|HOSP|EPR|HOSP|20261217101500||ADT^A01|MSG{n:D6}|P|2.5.1\r" +
        "EVN|A01|20261217101500\r" +
        $"PID|1||{100000 + n}^^^HOSP^MR~{900000 + n}^^^NHS^NH||PATIENT^TEST^A||19800101|F|||1 MAIN ST^^LEEDS^^LS1 1AA||0113 000 0000\r" +
        "PV1|1|I|WARD1^101^A||||1234^DOCTOR^A|||MED||||1|||1234^DOCTOR^A|IP|V12345\r" +
        string.Concat(Enumerable.Range(1, 10).Select(i => $"OBX|{i}|NM|CODE{i}^Test {i}||{i * 1.5}|mmol/L|1-10|N|||F\r")))
        .ToList();

    public static string NewOutputDir() => Path.Combine(Path.GetTempPath(), "hl7lib-bench", Guid.NewGuid().ToString("N"));

    public static void Cleanup(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    public static Task<Hl7ProcessingResult> RunAsync(List<string> messages, int parallelism, Workload workload, string outDir)
    {
        var options = new Hl7ProcessingOptions
        {
            MaxDegreeOfParallelism = parallelism,
            RetainMessages = workload != Workload.WriteFiles,
        };
        if (workload == Workload.WriteFiles)
            options.Output = new() { Mode = OutputMode.FilePerMessage, Directory = outDir };

        return new Hl7Pipeline(options).RunAsync(Hl7Source.FromStrings(messages), async (m, ct) =>
        {
            m["MSH-5"] = "NEW_RECEIVER";
            m["PID-5-1"] = m["PID-5-1"].ToUpperInvariant();
            m.SetValueInAll("OBX-11", "C");
            if (workload == Workload.SlowLookup) await Task.Delay(2, ct);
        });
    }
}

public static class QuickRun
{
    public static async Task RunAsync()
    {
        Console.WriteLine($"Cores: {Environment.ProcessorCount}");
        Console.WriteLine($"{"Workload",-14} {"Messages",8} {"Workers",8} {"Time (ms)",10} {"Msg/s",10} {"Speed-up",9}");
        foreach (var workload in Enum.GetValues<Workload>())
        foreach (int count in new[] { 500, 5000 })
        {
            if (workload == Workload.SlowLookup && count > 500) continue; // 5000 x 2 ms single-threaded is just slow
            var messages = Workloads.Generate(count);
            double baseline = 0;
            foreach (int workers in new[] { 1, 2, 4, 8, 16 })
            {
                await Measure(messages, workers, workload); // warm-up
                double ms = double.MaxValue;
                for (int i = 0; i < 3; i++) ms = Math.Min(ms, await Measure(messages, workers, workload)); // best of 3
                if (workers == 1) baseline = ms;
                Console.WriteLine($"{workload,-14} {count,8} {workers,8} {ms,10:F1} {count / (ms / 1000),10:F0} {baseline / ms,8:F1}x");
            }
        }
    }

    private static async Task<double> Measure(List<string> messages, int workers, Workload workload)
    {
        string dir = Workloads.NewOutputDir();
        try
        {
            var sw = Stopwatch.StartNew();
            var result = await Workloads.RunAsync(messages, workers, workload, dir);
            sw.Stop();
            if (result.SucceededCount != messages.Count) throw new InvalidOperationException(result.ToString());
            return sw.Elapsed.TotalMilliseconds;
        }
        finally
        {
            Workloads.Cleanup(dir);
        }
    }
}
