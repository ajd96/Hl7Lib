namespace Hl7Lib.Processing;

/// <summary>
/// Threads for work that mostly waits, for a disk or a network share for example. Opening, flushing and renaming a file block
/// their thread, and .NET's thread pool starts with one thread per processor and adds only one or two a second. With more
/// workers than that, most would wait for a thread instead of for the disk, and so would the rest of the program.
/// </summary>
internal sealed class BlockingThreads : TaskScheduler
{
    private static readonly BlockingThreads Shared = new();
    private static readonly TimeSpan IdleTime = TimeSpan.FromSeconds(5);

    private readonly object _lock = new(); // not a Lock: that cannot be waited on
    private readonly Queue<Task> _work = [];
    private int _idle;

    /// <summary>Does the work here or, when there are more workers than the thread pool has threads ready, on one of these threads.</summary>
    public static Task<T> RunAsync<T>(int workers, Func<Task<T>> work) =>
        PoolIsEnough(workers) || !Thread.CurrentThread.IsThreadPoolThread ? work() : StartAsync(workers, work);

    /// <summary>Starts the work on another thread: one of the pool's when it has enough for this many workers.</summary>
    public static Task<T> StartAsync<T>(int workers, Func<Task<T>> work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.DenyChildAttach | TaskCreationOptions.HideScheduler,
            PoolIsEnough(workers) ? Default : Shared).Unwrap();

    private static bool PoolIsEnough(int workers)
    {
        ThreadPool.GetMinThreads(out int ready, out _);
        return workers <= ready;
    }

    protected override void QueueTask(Task task)
    {
        lock (_lock)
        {
            if (_work.Count < _idle)
            {
                Monitor.Pulse(_lock);
            }
            else
            {
                try
                {
                    new Thread(DoWork) { IsBackground = true, Name = "Hl7Lib worker" }.UnsafeStart(); // each task brings its own context
                }
                catch (OutOfMemoryException)
                {
                    // The system allows no more threads, in a container for example.
                    ThreadPool.UnsafeQueueUserWorkItem(t => TryExecuteTask(t), task, preferLocal: false);
                    return;
                }
            }
            _work.Enqueue(task);
        }
    }

    private void DoWork()
    {
        while (true)
        {
            Task? task;
            lock (_lock)
            {
                while (!_work.TryDequeue(out task))
                {
                    _idle++;
                    bool woken = Monitor.Wait(_lock, IdleTime);
                    _idle--;
                    if (!woken && _work.Count == 0) return;
                }
            }
            TryExecuteTask(task);
        }
    }

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

    protected override IEnumerable<Task> GetScheduledTasks()
    {
        lock (_lock) return [.. _work];
    }
}
