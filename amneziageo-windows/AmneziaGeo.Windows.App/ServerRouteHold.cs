namespace AmneziaGeo.Windows.App;

/// <summary>
/// Удерживает прямой трафик до запуска туннеля с маршрутами сервера.
/// </summary>
internal sealed class ServerRouteHold : IDisposable
{
    private readonly Func<IDisposable?> _open;
    private IDisposable? _lease;

    /// <summary>
    /// ctor
    /// </summary>
    internal ServerRouteHold(Func<IDisposable?> open)
    {
        _open = open;
    }

    internal bool Ensure(bool required)
    {
        if (!required)
        {
            return true;
        }

        _lease ??= _open();
        return _lease is not null;
    }

    public void Dispose()
    {
        var lease = Interlocked.Exchange(ref _lease, null);
        lease?.Dispose();
    }
}
