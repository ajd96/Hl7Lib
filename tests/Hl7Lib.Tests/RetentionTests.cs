using System.Collections.Concurrent;
using Hl7Lib.Audit;
using Hl7Lib.Retention;

namespace Hl7Lib.Tests;

public sealed class RetentionTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private string Make(string relative, double ageDays, string content = "MSH|^~\\&|...")
    {
        string path = Path.Combine(_dir.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, Now.AddDays(-ageDays));
        return path;
    }

    private RetentionOptions Options(int days = 30) =>
        new() { Directory = _dir.Path, MaxAge = TimeSpan.FromDays(days), TimeProvider = new FixedClock() };

    [Fact]
    public void Deletes_only_matching_files_older_than_the_limit()
    {
        string old = Make("old.hl7", 31);
        string oldReport = Make("old.errors.txt", 40);
        string recent = Make("recent.hl7", 29);
        string other = Make("notes.docx", 400);
        string oldInSub = Make(Path.Combine("sub", "old.hl7"), 90);

        var report = new Hl7RetentionCleaner(Options()).Run(TestContext.Current.CancellationToken);

        Assert.False(File.Exists(old));
        Assert.False(File.Exists(oldReport));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(oldInSub)); // not recursive by default
        Assert.Equal(2, report.DeletedCount);
        Assert.Equal(0, report.FailedCount);
        Assert.True(report.BytesDeleted > 0);
    }

    [Fact]
    public void Recursive_cleans_sub_folders_and_can_remove_empty_ones()
    {
        string a = Make(Path.Combine("2026", "01", "a.hl7"), 100);
        string keep = Make(Path.Combine("2026", "12", "b.hl7"), 1);
        var options = Options();
        options.Recursive = true;
        options.DeleteEmptyFolders = true;

        new Hl7RetentionCleaner(options).Run(TestContext.Current.CancellationToken);

        Assert.False(File.Exists(a));
        Assert.False(Directory.Exists(Path.Combine(_dir.Path, "2026", "01")));
        Assert.True(File.Exists(keep));
        Assert.True(Directory.Exists(_dir.Path));
    }

    [Fact]
    public void Dry_run_reports_without_deleting()
    {
        string old = Make("old.hl7", 365);
        var options = Options();
        options.DryRun = true;

        var report = new Hl7RetentionCleaner(options).Run(TestContext.Current.CancellationToken);

        Assert.True(File.Exists(old));
        Assert.True(report.DryRun);
        Assert.Equal(old, Assert.Single(report.Deleted).Path);
    }

    [Fact]
    public void Abandoned_temp_files_from_this_library_are_removed()
    {
        string abandoned = Make("a.hl7.1a2b3c4d.tmp", 2);
        string inProgress = Make("b.hl7.5e6f7a8b.tmp", 0.01);
        string someoneElses = Make("report.1a2b3c4d.tmp", 30);

        new Hl7RetentionCleaner(Options()).Run(TestContext.Current.CancellationToken);

        Assert.False(File.Exists(abandoned));
        Assert.True(File.Exists(inProgress));
        Assert.True(File.Exists(someoneElses));
    }

    [Fact]
    public void Symbolic_links_are_never_followed_or_deleted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating links needs extra rights on Windows.");
        string outside = Path.Combine(_dir.Sub("outside"), "precious.hl7");
        File.WriteAllText(outside, "x");
        File.SetLastWriteTimeUtc(outside, Now.AddDays(-999));
        string clean = _dir.Sub("clean");
        File.CreateSymbolicLink(Path.Combine(clean, "link.hl7"), outside);
        Directory.CreateSymbolicLink(Path.Combine(clean, "linkdir"), Path.GetDirectoryName(outside)!);

        var options = Options();
        options.Directory = clean;
        options.Recursive = true;
        var report = new Hl7RetentionCleaner(options).Run(TestContext.Current.CancellationToken);

        Assert.True(File.Exists(outside));
        Assert.True(File.Exists(Path.Combine(clean, "link.hl7")));
        Assert.Equal(0, report.DeletedCount);
    }

    [Fact]
    public void Dangerous_settings_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Hl7RetentionCleaner(Options(0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Hl7RetentionCleaner(new RetentionOptions { Directory = _dir.Path, MaxAge = TimeSpan.FromMinutes(5) }));
        Assert.ThrowsAny<ArgumentException>(() => new Hl7RetentionCleaner(new RetentionOptions { MaxAge = TimeSpan.FromDays(1) }));

        var star = Options();
        star.Patterns.Add("*");
        Assert.Throws<ArgumentException>(() => new Hl7RetentionCleaner(star));

        var path = Options();
        path.Patterns.Add("../*.hl7");
        Assert.Throws<ArgumentException>(() => new Hl7RetentionCleaner(path));

        var root = Options();
        root.Directory = Path.GetPathRoot(_dir.Path)!;
        Assert.Throws<ArgumentException>(() => new Hl7RetentionCleaner(root).Run(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Each_deletion_is_audited_without_reading_contents()
    {
        Make("old.hl7", 31, "MSH|^~\\&|A|B|C|D|x||ADT^A01|1|P|2.5.1\rPID|1||999||SECRET^PATIENT\r");
        var events = new ConcurrentQueue<Hl7AuditEvent>();
        var options = Options();
        options.Audit = new CallbackAuditSink(events.Enqueue);

        var report = new Hl7RetentionCleaner(options).Run(TestContext.Current.CancellationToken);

        var e = Assert.Single(events);
        Assert.Equal(Hl7AuditEventType.RetentionDelete, e.Type);
        Assert.Equal("Deleted", e.Outcome);
        Assert.Equal(report.RunId, e.RunId);
        Assert.EndsWith("old.hl7", e.File);
        Assert.DoesNotContain("SECRET", e.ToJson());
    }
}
