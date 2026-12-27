using Android.App;
using Android.Content;
using Android.OS;
using AmneziaGeo.Decl;
using AmneziaGeo.Localization;
using AndroidUri = Android.Net.Uri;

namespace AmneziaGeo.Android.Ui;

/// <summary>
/// Открывает переданный файл, текст или ссылку в черновике конфигурации.
/// </summary>
[Activity(
    Exported = true,
    NoHistory = true,
    ExcludeFromRecents = true,
    Theme = "@android:style/Theme.Translucent.NoTitleBar")]
[IntentFilter(new[] { Intent.ActionSend }, Categories = new[] { Intent.CategoryDefault }, DataMimeType = "text/plain")]
[IntentFilter(new[] { Intent.ActionView }, Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataSchemes = new[] { "vpn", "vless", "vmess", "trojan" })]
[IntentFilter(new[] { Intent.ActionView }, Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable }, DataScheme = ImportCodec.AppScheme)]
[IntentFilter(new[] { Intent.ActionView },
    Categories = new[] { Intent.CategoryDefault },
    DataSchemes = new[] { "content", "file" },
    DataMimeTypes = new[] { "text/plain", "application/octet-stream", "application/json", "application/x-wireguard-profile" })]
public sealed class ImportActivity : Activity
{
    /// <summary>
    /// Дополнение намерения окна с переданным текстом.
    /// </summary>
    internal const string TextExtra = "org.amneziageo.android.extra.IMPORT_TEXT";

    /// <inheritdoc/>
    protected override async void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var intent = Intent;
        var text = default(string);
        if (intent?.Action == Intent.ActionView && intent.Data is { Scheme: "content" or "file" } uri)
        {
            var resolver = ContentResolver;
            var timeout = TimeSpan.FromSeconds(15);
            try
            {
                var reading = Task.Run(() => ReadFile(resolver, uri));
                text = await reading.WaitAsync(timeout);
            }
            catch (Exception ex)
            {
                using var error = global::Java.Lang.Throwable.FromException(ex);
                global::Android.Util.Log.Warn("ImportActivity", error, "Could not read the configuration file");
            }

            if (IsFinishing || IsDestroyed)
            {
                return;
            }

            if (text is null)
            {
                var message = Loc.Instance.Get("Android_ImportFileFailed");
                using var toast = global::Android.Widget.Toast.MakeText(this, message, global::Android.Widget.ToastLength.Long);
                toast?.Show();
                Finish();
                return;
            }
        }
        else
        {
            text = Text(intent);
        }

        var open = new Intent(this, typeof(MainActivity));
        open.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        if (text is not null)
        {
            open.PutExtra(TextExtra, text);
        }

        StartActivity(open);
        Finish();
    }

    private static string? ReadFile(
        ContentResolver? resolver,
        AndroidUri uri)
    {
        if (uri.Scheme == "file")
        {
            if (uri.Path is not { Length: > 0 } path)
            {
                return null;
            }

            using var file = new Java.IO.File(path);
            if (!file.CanonicalPath.StartsWith("/storage/", StringComparison.Ordinal))
            {
                return null;
            }
        }

        using var stream = resolver?.OpenInputStream(uri);
        return stream is null ? null : ImportCodec.ReadFile(stream);
    }

    private static string? Text(Intent? intent)
    {
        var text = intent?.Action == Intent.ActionSend
            ? intent.GetStringExtra(Intent.ExtraText) ?? intent.GetCharSequenceExtra(Intent.ExtraText)?.ToString()
            : intent?.DataString;
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
