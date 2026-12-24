using System.Text;

namespace Hl7Lib.Tests;

/// <summary>Random messages, in random character sets, framed and changed at random: what is written must read back the same.</summary>
public sealed class RandomMessageTests
{
    private static readonly (string Charset, string[] Characters)[] Charsets =
    [
        ("", ["é", "Ж", "你", "😀"]), ("8859/1", ["é", "ß"]), ("8859/2", ["Ł", "ę"]), ("8859/5", ["Ж", "я"]), ("8859/7", ["Ω", "δ"]),
        ("GB 18030-2000", ["你", "é", "😀"]), ("KS X 1001", ["한"]), ("BIG-5", ["中"]), ("UNICODE UTF-8", ["Ł", "你"]),
    ];

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 8)];

    private static T Pick<T>(Random random, params T[] from) => from[random.Next(from.Length)];

    private static string RandomMessage(Random random, int id)
    {
        var (charset, characters) = Pick(random, Charsets);
        string delimiters = Pick(random, "|^~\\&", "#$%!*");
        char field = delimiters[0], escape = delimiters[3];
        var encoding = Hl7Charset.FromName(charset)!;
        var text = new StringBuilder("MSH" + delimiters + string.Join(field, "", "A", "B", "C", "D", "2026", "", "ADT", $"M{id}", "P", "2.5.1", "", "", "", "", "", charset));
        for (int segments = random.Next(1, 5); segments > 0; segments--)
        {
            text.Append('\r').Append(Pick(random, "PID", "OBX", "NTE"));
            for (int length = random.Next(20); length > 0; length--)
            {
                text.Append(random.Next(6) switch
                {
                    0 or 1 => field.ToString(),
                    2 => Pick(random, delimiters[1], delimiters[2], delimiters[4]).ToString(),
                    3 => Pick(random, characters),
                    4 => $"{escape}{Pick(random, "F", "S", "T", "R", "E", ".br", "X" + Convert.ToHexString(encoding.GetBytes(Pick(random, characters))))}{escape}",
                    _ => ((char)random.Next('A', 'Z' + 1)).ToString(),
                });
            }
        }
        // A segment name must be followed by the field separator.
        string[] lines = text.ToString().Split('\r');
        return string.Join('\r', lines.Select(l => l.Length > 3 && l[3] != field ? l.Insert(3, field.ToString()) : l));
    }

    /// <summary>Every value in the message, with where it is.</summary>
    private static string Values(Hl7Message message) => string.Join(' ', message.Segments.Select(s => s.Name + string.Concat(
        s.Fields.Skip(s.IsHeader ? 2 : 0).SelectMany((f, field) => f.Repetitions.SelectMany((r, repetition) => r.Components.SelectMany((c, component) =>
            Enumerable.Range(1, c.SubComponentCount).Select(sub => (Value: c.GetSubComponent(sub), Text: $"[{field},{repetition},{component},{sub}]={c.GetSubComponent(sub)}"))
                .Where(v => v.Value.Length > 0).Select(v => v.Text)))))));

    private static byte[] Encode(string text) => Hl7Charset.Encode(text);

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Framed_messages_never_mix(int seed)
    {
        var random = new Random(seed);
        for (int round = 0; round < 300; round++)
        {
            var bytes = new List<byte>();
            var expected = new List<string>();
            for (int count = random.Next(1, 5); count > 0; count--)
            {
                string text = RandomMessage(random, count);
                expected.Add(Values(Hl7Message.Parse(text)));
                byte[] message = Encode(text);
                string lineBreak = Pick(random, "\r", "\n", "\r\n");
                bytes.AddRange(Encoding.ASCII.GetBytes(Pick(random, "", "\x0B", "\r\n\x0B")));
                foreach (byte b in message)
                {
                    if (b == '\r') bytes.AddRange(Encoding.ASCII.GetBytes(lineBreak));
                    else bytes.Add(b);
                }
                bytes.AddRange(Encoding.ASCII.GetBytes(Pick(random, "\x1C\r", "\x1C", "\r\x1C\r", "\r", "\n", "\r\n", "\r\x1C", "\x1C\r\n\r\n")));
            }
            Assert.Equal(expected, Hl7Parser.ParseMany(Hl7Charset.Decode([.. bytes])).Select(Values));
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void Changed_messages_read_back_the_same(int seed)
    {
        var random = new Random(seed);
        for (int round = 0; round < 300; round++)
        {
            var message = Hl7Message.Parse(RandomMessage(random, round));
            for (int changes = random.Next(5); changes > 0; changes--)
            {
                var segment = message.Segments[random.Next(1, message.Segments.Count)];
                string value = string.Concat(Enumerable.Range(0, random.Next(6)).Select(_ => Pick(random, "a", "|", "^", "\\", "&", "~", "#", "\r", "\n", "\x0B", "\x1C", "MSH|", "\\X41\\", "é")));
                int field = random.Next(1, 9), component = random.Next(1, 4), sub = random.Next(1, 3);
                switch (random.Next(4))
                {
                    case 0:
                        message["MSH-18"] = "UNICODE UTF-8";
                        break;
                    case 1:
                        segment.TrimTrailingEmptyFields();
                        break;
                    default:
                        segment.SetValue(field, value, component, sub);
                        Assert.Equal(value, segment.GetValue(field, component, sub));
                        break;
                }
            }
            message["MSH-18"] = "UNICODE UTF-8"; // so that every character fits

            string expected = Values(message);
            Assert.Equal(expected, Values(message.Clone()));
            Assert.Equal(expected, Values(Hl7Message.Parse(Hl7Charset.Decode(Encode(message.ToString())))));
        }
    }
}
