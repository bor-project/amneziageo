using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal static class SettingChangeSignal
{
    internal static IDisposable? Listen(string name, Action changed, ILogger logger)
    {
        try
        {
            return new Listener(name, changed);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            logger.LogWarning(ex, "Setting notification {Name} is unavailable, using periodic reconciliation", name);
            return null;
        }
    }

    internal static void Notify(string name)
    {
        try
        {
            if (EventWaitHandleAcl.TryOpenExisting(name, EventWaitHandleRights.Modify, out var signal))
            {
                using (signal)
                {
                    signal.Set();
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            System.Diagnostics.Trace.TraceWarning("Setting notification {0} failed: {1}", name, ex);
        }
    }

    private sealed class Listener : IDisposable
    {
        private readonly EventWaitHandle _signal;
        private readonly RegisteredWaitHandle _registration;

        /// <summary>
        /// ctor
        /// </summary>
        internal Listener(string name, Action changed)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = new EventWaitHandleSecurity();
            var owner = identity.User ?? new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var ownerAccess = new EventWaitHandleAccessRule(owner, EventWaitHandleRights.FullControl, AccessControlType.Allow);
            var adminAccess = new EventWaitHandleAccessRule(administrators, EventWaitHandleRights.Modify, AccessControlType.Allow);
            security.AddAccessRule(ownerAccess);
            security.AddAccessRule(adminAccess);
            _signal = EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, security);
            _registration = ThreadPool.RegisterWaitForSingleObject(
                _signal, (_, _) => changed(), null, Timeout.Infinite, false);
        }

        public void Dispose()
        {
            _registration.Unregister(null);
            _signal.Dispose();
        }
    }
}
