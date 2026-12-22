using Android.App;
using Android.Content;
using AmneziaGeo.Android.Engine;
using AmneziaGeo.Decl;
using AmneziaGeo.Localization;

namespace AmneziaGeo.Android.Ui.Services;

/// <summary>
/// Уведомление о найденной версии приложения: единственное, что ставит отметку на значок, и держится, пока эта
/// версия не установлена.
/// </summary>
internal static class UpdateFound
{
    private const string ChannelId = "amneziageo.update-found";
    private const int NotificationId = 0x7A21;
    private const string MarkerName = "update-found";

    private static readonly Lock _gate = new();
    private static volatile string? _pending;

    /// <summary>
    /// Сообщает о новой версии или снимает уведомление.
    /// </summary>
    public static void Tell(Context context, string version)
    {
        if (version.Length == 0)
        {
            Withdraw(context);
            return;
        }

        lock (_gate)
        {
            var announced = Announced(context);
            _pending = string.Equals(announced, version, StringComparison.Ordinal) ? null : version;
            PostPending(context);
        }
    }

    /// <summary>
    /// Повторяет отложенное уведомление после изменения разрешений.
    /// </summary>
    public static void RetryPending()
    {
        if (_pending is null)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            lock (_gate)
            {
                PostPending(Application.Context);
            }
        });
    }

    /// <summary>
    /// Отменяет отложенное уведомление предыдущего источника.
    /// </summary>
    public static void ForgetPending()
    {
        lock (_gate)
        {
            _pending = null;
        }
    }

    private static void PostPending(Context context)
    {
        if (_pending is { } version && Post(context, version))
        {
            _pending = null;
            Mark(context, version);
        }
    }

    /// <summary>
    /// Снимает уведомление о версии, которая уже стоит.
    /// </summary>
    public static void Settle(Context context)
    {
        var announced = Announced(context);
        if (announced.Length > 0 && !UpdateFeed.IsUpdate(announced, Installed(context)))
        {
            Withdraw(context);
        }
    }

    private static bool Post(Context context, string version)
    {
        try
        {
            if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager
                || !manager.AreNotificationsEnabled())
            {
                return false;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                var name = Loc.Instance.Get("Android_UpdateFoundChannel");
                using var channel = new NotificationChannel(ChannelId, name, NotificationImportance.Low);
                manager.CreateNotificationChannel(channel);
                using var active = manager.GetNotificationChannel(ChannelId);
                if (active is null || active.Importance == NotificationImportance.None)
                {
                    return false;
                }
            }

            var text = Loc.Instance.Get("Android_UpdateFound", version);
            using var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
                ? new Notification.Builder(context, ChannelId)
                : new Notification.Builder(context);
            builder
                .SetContentTitle("AmneziaGeo")
                .SetContentText(text)
                .SetSmallIcon(global::Android.Resource.Drawable.StatSysDownloadDone)
                .SetShowWhen(false);
            if (TunnelNotices.Icon(context) is { } launch)
            {
                var flags = PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent;
                var intent = PendingIntent.GetActivity(context, NotificationId, launch, flags);
                builder.SetContentIntent(intent);
            }

            using var notification = builder.Build();
            manager.Notify(NotificationId, notification);
            return true;
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("AmneziaGeo", error, "the notification of the update was not posted");
            return false;
        }
    }

    /// <summary>
    /// Снимает уведомление и забывает версию, о которой сказано.
    /// </summary>
    public static void Withdraw(Context context)
    {
        lock (_gate)
        {
            _pending = null;
            try
            {
                var manager = context.GetSystemService(Context.NotificationService) as NotificationManager;
                manager?.Cancel(NotificationId);
                var marker = MarkerPath(context);
                System.IO.File.Delete(marker);
            }
            catch (Exception ex)
            {
                using var error = global::Java.Lang.Throwable.FromException(ex);
                global::Android.Util.Log.Warn("AmneziaGeo", error, "the notification of the update was not taken off");
            }
        }
    }

    // Версия, о которой уже сказано.
    private static string Announced(Context context)
    {
        try
        {
            var marker = MarkerPath(context);
            return System.IO.File.Exists(marker) ? System.IO.File.ReadAllText(marker).Trim() : string.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("AmneziaGeo", "the announced update was not read: " + ex);
            return string.Empty;
        }
    }

    private static void Mark(Context context, string version)
    {
        try
        {
            System.IO.File.WriteAllText(MarkerPath(context), version);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("AmneziaGeo", "the announced update was not kept: " + ex);
        }
    }

    // Версия этой сборки по словам системы.
    private static string Installed(Context context)
    {
        try
        {
            var name = context.PackageName;
            return (name is null ? null : context.PackageManager?.GetPackageInfo(name, 0)?.VersionName) ?? string.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("AmneziaGeo", "the installed version was not read: " + ex);
            return string.Empty;
        }
    }

    private static string MarkerPath(Context context)
        => System.IO.Path.Combine(context.FilesDir?.AbsolutePath ?? System.IO.Path.GetTempPath(), MarkerName);
}
