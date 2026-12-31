namespace AmneziaGeo.Windows.App.Fleet;

internal sealed class CarrierPromotion
{
    private readonly TaskCompletionSource<uint> _request = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _observed;
    private volatile uint _confirmed;

    internal Task? Signal => _observed ? null : _request.Task;

    internal bool Request(uint pid)
    {
        if (pid == 0)
        {
            return false;
        }

        _request.TrySetResult(pid);
        return _confirmed == pid;
    }

    internal bool Receive(uint pid)
    {
        if (_confirmed != 0 || !_request.Task.IsCompletedSuccessfully)
        {
            return false;
        }

        _observed = true;
        return _request.Task.Result == pid;
    }

    internal void Confirm(uint pid)
    {
        if (_observed && _request.Task.Result == pid)
        {
            _confirmed = pid;
        }
    }
}
