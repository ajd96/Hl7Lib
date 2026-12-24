using System.Collections.Concurrent;

namespace Hl7Lib.Output;

/// <summary>
/// Lets small files be flushed to a disk one after the other where that is quick. When two flushes meet, Windows often lets one of
/// them wait for the next tick of its clock, 15 ms, while a fast disk needs a tenth of a millisecond for each: four workers needed
/// five times as long as one. On a slow disk or a network share, where each takes long, several at the same time are faster.
/// </summary>
internal sealed class FlushTurns(TimeProvider clock)
{
    /// <summary>After this many slow ones in a row, they are no longer done one after the other.</summary>
    internal const int SlowInARow = 4;

    /// <summary>A flush that takes longer is slow.</summary>
    internal static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(1);

    /// <summary>After this time a slow disk is tried again: it may only have been busy.</summary>
    internal static readonly TimeSpan TryAgainAfter = TimeSpan.FromSeconds(10);

    private static readonly ConcurrentDictionary<string, FlushTurns> Disks = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _turn = new();
    private readonly long _start = clock.GetTimestamp();
    private int _slowOnes;
    private long _slowUntil; // ticks since the start

    /// <summary>Nobody waits longer for a turn, so one flush that hangs does not hold up the others.</summary>
    internal TimeSpan LongestWait { get; init; } = TimeSpan.FromMilliseconds(100);

    internal bool IsSlow => clock.GetElapsedTime(_start).Ticks < Volatile.Read(ref _slowUntil);

    /// <summary>Flushes a small file, or a folder. Only on Windows does it wait for its turn.</summary>
    /// <param name="path">The full path of the file or folder.</param>
    /// <param name="flush">What to do. Its result is false when it could not be done, which says nothing about the disk.</param>
    public static bool Flush(string path, Func<bool> flush) => OperatingSystem.IsWindows()
        ? Disks.GetOrAdd(Path.GetPathRoot(path) ?? string.Empty, _ => new(TimeProvider.System)).Flush(flush)
        : flush();

    internal bool Flush(Func<bool> flush)
    {
        if (!IsSlow && _turn.TryEnter(LongestWait))
        {
            try
            {
                if (!IsSlow) // still, after waiting
                {
                    long started = clock.GetTimestamp();
                    if (!flush()) return false;
                    _slowOnes = clock.GetElapsedTime(started) > Quick ? _slowOnes + 1 : 0;
                    if (_slowOnes == SlowInARow)
                    {
                        _slowOnes = 0;
                        Volatile.Write(ref _slowUntil, (clock.GetElapsedTime(_start) + TryAgainAfter).Ticks);
                    }
                    return true;
                }
            }
            finally
            {
                _turn.Exit();
            }
        }
        return flush();
    }
}
