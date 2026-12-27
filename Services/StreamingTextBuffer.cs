using System.Text;
using Microsoft.UI.Dispatching;

namespace QuickTranslate.Services;

/// <summary>
/// Consumes a token stream off the UI thread and coalesces updates onto the
/// DispatcherQueue at a steady frame cadence so rapid SSE chunks never flood
/// the UI thread or trigger per-token layout passes.
/// </summary>
internal sealed class StreamingTextBuffer : IDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string> _onFlush;
    private readonly DispatcherQueueTimer _timer;
    private readonly object _gate = new();
    private readonly StringBuilder _builder = new();
    private readonly int _intervalMs;
    private string _lastSnapshot = string.Empty;
    private bool _dirty;
    private bool _hasFlushedFirst;
    private bool _disposed;

    public StreamingTextBuffer(DispatcherQueue dispatcher, Action<string> onFlush, int intervalMs = 24)
    {
        _dispatcher = dispatcher;
        _onFlush = onFlush;
        _timer = dispatcher.CreateTimer();
        _intervalMs = Math.Max(16, intervalMs);
        _timer.Interval = TimeSpan.FromMilliseconds(_intervalMs);
        _timer.IsRepeating = true;
        _timer.Tick += OnTick;
    }

    public async Task<string> ConsumeAsync(IAsyncEnumerable<string> stream, CancellationToken cancellationToken)
    {
        _timer.Start();
        try
        {
            await ConsumeOffUiThreadAsync(stream, cancellationToken);
            return GetText();
        }
        finally
        {
            _timer.Stop();
        }
    }

    private async Task ConsumeOffUiThreadAsync(IAsyncEnumerable<string> stream, CancellationToken cancellationToken)
    {
        await foreach (var chunk in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(chunk))
            {
                continue;
            }

            var triggerImmediateFlush = false;
            lock (_gate)
            {
                _builder.Append(chunk);
                _dirty = true;
                if (!_hasFlushedFirst)
                {
                    _hasFlushedFirst = true;
                    triggerImmediateFlush = true;
                }
            }

            if (triggerImmediateFlush)
            {
                _dispatcher.TryEnqueue(FlushIfDirty);
            }
        }
    }

    public string GetText()
    {
        lock (_gate)
        {
            return _dirty ? _builder.ToString() : _lastSnapshot;
        }
    }

    private void OnTick(DispatcherQueueTimer sender, object args) => FlushIfDirty();

    private void FlushIfDirty()
    {
        if (_disposed)
        {
            return;
        }

        string? snapshot = null;
        lock (_gate)
        {
            if (!_dirty)
            {
                return;
            }

            snapshot = _lastSnapshot = _builder.ToString();
            _dirty = false;
        }

        // Long responses allocate a full UTF-16 string per frame. Keep the first token immediate.
        int multiplier = snapshot.Length switch { >= 32768 => 4, >= 8192 => 2, _ => 1 };
        var interval = TimeSpan.FromMilliseconds((double)_intervalMs * multiplier);
        if (_timer.Interval != interval) _timer.Interval = interval;
        _onFlush(snapshot);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
    }
}
