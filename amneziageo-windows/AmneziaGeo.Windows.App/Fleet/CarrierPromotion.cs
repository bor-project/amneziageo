namespace AmneziaGeo.Windows.App.Fleet;

internal sealed class CarrierPromotion
{
    private readonly Lock _gate = new();
    private TaskCompletionSource<uint> _request = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _observed;
    private uint _confirmed;
    private uint _demoted;

    internal Task? Signal
    {
        get
        {
            lock (_gate)
            {
                return _demoted != 0 ? Task.CompletedTask : _observed ? null : _request.Task;
            }
        }
    }

    internal bool Request(uint pid)
    {
        if (pid == 0)
        {
            return false;
        }

        lock (_gate)
        {
            _request.TrySetResult(pid);
            return _confirmed == pid;
        }
    }

    internal bool Receive(uint pid)
    {
        lock (_gate)
        {
            if (_confirmed != 0 || !_request.Task.IsCompletedSuccessfully)
            {
                return false;
            }

            _observed = true;
            return _request.Task.Result == pid;
        }
    }

    internal void Confirm(uint pid)
    {
        lock (_gate)
        {
            if (_observed && _request.Task.IsCompletedSuccessfully && _request.Task.Result == pid)
            {
                _confirmed = pid;
            }
        }
    }

    internal void Demote(uint pid)
    {
        lock (_gate)
        {
            _demoted = pid;
            _confirmed = 0;
            _observed = false;
            _request = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal bool ReceiveDemotion(uint pid)
    {
        lock (_gate)
        {
            var demoted = _demoted;
            _demoted = 0;
            return demoted != 0 && demoted == pid;
        }
    }
}
