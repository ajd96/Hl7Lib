namespace Hl7Lib.Tests;

internal static class TestData
{
    // Fictional patient data, for tests only.
    public const string AdtA01 =
        "MSH|^~\\&|SENDAPP|SENDFAC|RECVAPP|RECVFAC|20261217101500||ADT^A01^ADT_A01|MSG00001|P|2.5.1\r" +
        "EVN|A01|20261217101500\r" +
        "PID|1||12345^^^HOSP^MR~67890^^^NHS^NH||DOE^JANE^Q||19800101|F|||1 MAIN ST^^LEEDS^^LS1 1AA||\r" +
        "PV1|1|I|WARD1^101^A\r" +
        "OBX|1|NM|GLU^Glucose||5.4|mmol/L\r" +
        "OBX|2|NM|HGB^Haemoglobin||135|g/L\r";

    public static string Adt(int n, string trigger = "A01") =>
        $"MSH|^~\\&|SENDAPP|SENDFAC|RECVAPP|RECVFAC|20261217101500||ADT^{trigger}|MSG{n:D5}|P|2.5.1\r" +
        $"PID|1||{10000 + n}^^^HOSP^MR||PATIENT^TEST{n}||19800101|F\r" +
        "PV1|1|I\r";
}

/// <summary>A temporary folder deleted after each test.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir() => Directory.CreateDirectory(Path);

    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hl7lib-tests", Guid.NewGuid().ToString("N"));

    public string Sub(string name)
    {
        string p = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(p);
        return p;
    }

    public string[] Files(string sub = "", string pattern = "*") =>
        Directory.GetFiles(System.IO.Path.Combine(Path, sub), pattern, SearchOption.AllDirectories).Order().ToArray();

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}
