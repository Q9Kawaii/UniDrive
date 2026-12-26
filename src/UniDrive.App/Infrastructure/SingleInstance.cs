namespace UniDrive.App.Infrastructure;

/// <summary>Keeps one copy of the app per Windows session and lets later launches wake it.</summary>
internal sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\UniDrive.App.Instance";
    private const string EventName = @"Local\UniDrive.App.Show";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private RegisteredWaitHandle? _registration;

    public SingleInstance(TimeSpan wait)
    {
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
        _mutex = new Mutex(true, MutexName, out var createdNew);
        IsFirst = createdNew || (wait > TimeSpan.Zero && TryAcquire(wait));
    }

    public bool IsFirst { get; }

    private bool TryAcquire(TimeSpan wait)
    {
        try
        {
            return _mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    public void SignalFirst()
    {
        NativeMethods.AllowSetForegroundWindow(-1);
        _show.Set();
    }

    public void ListenForActivation(Action activate) =>
        _registration = ThreadPool.RegisterWaitForSingleObject(
            _show, (_, _) => activate(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Dispose()
    {
        _registration?.Unregister(null);
        // Released explicitly so a copy that is waiting for it can carry on at once.
        if (IsFirst) _mutex.ReleaseMutex();
        _mutex.Dispose();
        _show.Dispose();
    }
}
