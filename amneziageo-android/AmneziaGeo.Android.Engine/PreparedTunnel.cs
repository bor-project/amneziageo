using Android.Content;
using Android.OS;

namespace AmneziaGeo.Android.Engine;

/// <summary>
/// Передаёт дубликат дескриптора TUN процессу VPN.
/// </summary>
public sealed class PreparedTunnel : Binder
{
    private const string Extra = "org.amneziageo.android.PREPARED";
    private const int Transfer = 1;
    private readonly object _gate = new();
    private ParcelFileDescriptor? _descriptor;
    public PreparationProfile Profile { get; }

    /// <summary>
    /// ctor
    /// </summary>
    public PreparedTunnel(
        ParcelFileDescriptor descriptor,
        PreparationProfile profile)
    {
        _descriptor = descriptor;
        Profile = profile;
    }

    public void Attach(Intent command)
    {
        using var args = new Bundle();
        args.PutBinder(Extra, this);
        command.PutExtra(Extra, args);
    }

    public void Close()
    {
        lock (_gate)
        {
            using var descriptor = _descriptor;
            _descriptor = null;
            descriptor?.Close();
        }
    }

    protected override bool OnTransact(
        int code,
        Parcel data,
        Parcel? reply,
        int flags)
    {
        if (code != Transfer)
        {
            return base.OnTransact(code, data, reply, flags);
        }

        if (reply is null || CallingUid != global::Android.OS.Process.MyUid())
        {
            return false;
        }

        lock (_gate)
        {
            if (_descriptor?.FileDescriptor is not { } descriptor)
            {
                return false;
            }

            reply.WriteFileDescriptor(descriptor);
            return true;
        }
    }

    internal static IBinder? Source(Intent command)
    {
        using var args = command.GetBundleExtra(Extra);
        return args?.GetBinder(Extra);
    }

    internal static ParcelFileDescriptor? Receive(IBinder source)
    {
        using var data = Parcel.Obtain();
        using var reply = Parcel.Obtain();
        try
        {
            var accepted = source.Transact(Transfer, data, reply, TransactionFlags.None);
            return accepted ? reply.ReadFileDescriptor() : null;
        }
        finally
        {
            data.Recycle();
            reply.Recycle();
        }
    }
}
