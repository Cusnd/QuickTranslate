using System;
using System.Runtime;
using System.Windows.Threading;

namespace QuickTranslate.Windows;

// All changes to idle state are serialized by the UI dispatcher.
internal sealed class IdleMemoryReclaimer : IDisposable
{
    private readonly Func<bool> _isQuiet;
    private readonly Action _collect;
    private readonly DispatcherTimer _timer;
    private int _operations;
    private bool _pending, _disposed;

    public IdleMemoryReclaimer(Dispatcher dispatcher, Func<bool> isQuiet, TimeSpan? delay = null, Action? collect = null)
    {
        _isQuiet = isQuiet;
        _collect = collect ?? Collect;
        _timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, dispatcher)
            { Interval = delay ?? TimeSpan.FromSeconds(30) };
        _timer.Tick += OnIdle;
    }

    public void Interrupt() => _timer.Stop();

    public IDisposable BeginOperation()
    {
        Interrupt();
        _operations++;
        return new Operation(this);
    }

    private sealed class Operation(IdleMemoryReclaimer owner) : IDisposable
    {
        private bool _ended;
        public void Dispose()
        {
            if (_ended) return;
            _ended = true;
            owner._operations--;
            owner.Recheck();
        }
    }

    public void WindowUseEnded()
    {
        _pending = true;
        Interrupt();
        Recheck();
    }

    private bool CanCollect => !_disposed && _pending && _operations == 0 && _isQuiet();

    public void Recheck()
    {
        if (!CanCollect) Interrupt();
        else if (!_timer.IsEnabled) _timer.Start();
    }

    private void OnIdle(object? sender, EventArgs e)
    {
        _timer.Stop();
        if (!CanCollect) return;
        _pending = false;
        _collect();
    }

    private static void Collect()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnIdle;
    }
}
