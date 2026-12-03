using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Storage;

namespace TechnicallyReal.Promo;

/// <summary>
/// "Our other apps" - cross-promotes the publisher's Store and web apps. The page
/// displays the last successfully cached public manifest immediately, refreshes it
/// from GitHub, and retains bundled assets as an offline first-run fallback. The app
/// the page is running inside is filtered out by package family name.
/// </summary>
/// <remarks>
/// The bundled manifest is only as current as the consuming app's pin, so on a first visit
/// showing it straight away flashed a shorter list that the refresh then replaced. With no
/// cache the page waits briefly for the refresh, and shows the bundled list only if it is slow.
/// A refresh that finds the manifest unchanged leaves the cards alone rather than rebuilding them.
/// </remarks>
public sealed partial class PromotedAppsPage : Page
{
    private static readonly Uri ManifestUri = new(
        "https://raw.githubusercontent.com/Dynamic-Solutions-Canada/apps-promo/main/Assets/PromotedApps/apps.json");

    /// <summary>How long a first visit waits for the live catalog before showing the bundled one.</summary>
    private static readonly TimeSpan FirstVisitWait = TimeSpan.FromMilliseconds(1500);

    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>One promoted-app card (bound by the ItemsControl template).</summary>
    public sealed class PromotedApp
    {
        public string Destination { get; init; } = "";
        public string ActionLabel { get; init; } = "";
        public string Name { get; init; } = "";
        public string Blurb { get; init; } = "";
        public ImageSource? Icon { get; init; }
    }

    public PromotedAppsPage()
    {
        InitializeComponent();

        ApplyText();

        // A cached catalog is shown at once. Without one, the bundled catalog waits for the
        // refresh in PromotedAppsPage_Loaded, so a first visit does not show a stale list.
        List<PromotedApp> cached = LoadApps(GetCacheDirectory());
        if (cached.Count > 0)
        {
            AppList.ItemsSource = cached;
        }

        Loaded += PromotedAppsPage_Loaded;
        Loaded += (_, _) =>
        {
            PromoLocalization.Changed -= PromoLocalization_Changed;
            PromoLocalization.Changed += PromoLocalization_Changed;
        };
        Unloaded += (_, _) => PromoLocalization.Changed -= PromoLocalization_Changed;
    }

    /// <summary>
    /// Refreshes the central manifest once after the page loads. Existing cards stay
    /// visible if GitHub is unavailable or returns unusable data, and are left untouched
    /// when the manifest has not changed.
    /// </summary>
    private async void PromotedAppsPage_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= PromotedAppsPage_Loaded;

        Task<RefreshResult> refresh = RefreshCacheAsync();

        // First visit: give the live catalog a moment, then fall back to the bundled one.
        if (AppList.ItemsSource == null)
        {
            Task first = await Task.WhenAny(refresh, Task.Delay(FirstVisitWait));
            if (first != refresh)
            {
                AppList.ItemsSource = LoadApps(GetBundledDirectory());
            }
        }

        RefreshResult result = await refresh;
        if (result.Apps.Count > 0 && (result.Changed || AppList.ItemsSource == null))
        {
            AppList.ItemsSource = result.Apps;
        }
        else if (AppList.ItemsSource == null)
        {
            // Offline first visit: the refresh failed before the wait ran out.
            AppList.ItemsSource = LoadApps(GetBundledDirectory());
        }
    }

    /// <summary>A refresh's apps, empty on failure, and whether the cached manifest changed.</summary>
    private readonly record struct RefreshResult(List<PromotedApp> Apps, bool Changed);

    /// <summary>Re-applies the page's text after the consumer changes its UI language.</summary>
    private void PromoLocalization_Changed()
    {
        void Apply()
        {
            ApplyText();
            AppList.ItemsSource = LoadDisplayedApps();
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            DispatcherQueue.TryEnqueue(Apply);
        }
    }

    private void ApplyText()
    {
        // Picks the right CJK font fallback (Japanese vs Simplified Chinese glyphs).
        Language = PromoLocalization.CurrentWording;
        TitleText.Text = PromoLocalization.Get("Our other apps");
        SubtitleText.Text = PromoLocalization.Get("More apps from Dynamic Solutions (CA).");
    }

    /// <summary>Loads the cached manifest, or the bundled one on a first offline visit.</summary>
    private static List<PromotedApp> LoadDisplayedApps()
    {
        List<PromotedApp> apps = LoadApps(GetCacheDirectory());
        return apps.Count > 0 ? apps : LoadApps(GetBundledDirectory());
    }

    /// <summary>Returns the immutable promo assets shipped with the consuming app.</summary>
    private static string GetBundledDirectory()
    {
        return Path.Combine(AppContext.BaseDirectory, "Assets", "PromotedApps");
    }

    /// <summary>
    /// Returns app-local persistent storage for the last successful promo refresh.
    /// Unpackaged development runs fall back to the user's local application data.
    /// </summary>
    private static string GetCacheDirectory()
    {
        try
        {
            return Path.Combine(ApplicationData.Current.LocalFolder.Path, "PromotedApps");
        }
        catch
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TechnicallyReal",
                "PromotedApps");
        }
    }

    /// <summary>
    /// Downloads a changed manifest and all of its relative icons, then publishes the
    /// manifest to the cache last so readers never observe a partially refreshed set.
    /// Returns no apps on failure, leaving the currently displayed data intact, and
    /// <c>Changed</c> false when the cached manifest was already current.
    /// </summary>
    private static async Task<RefreshResult> RefreshCacheAsync()
    {
        try
        {
            string cacheDirectory = GetCacheDirectory();
            string cachedManifestPath = Path.Combine(cacheDirectory, "apps.json");
            string manifest = await HttpClient.GetStringAsync(ManifestUri);

            if (File.Exists(cachedManifestPath) &&
                string.Equals(await File.ReadAllTextAsync(cachedManifestPath), manifest, StringComparison.Ordinal))
            {
                return new RefreshResult(LoadApps(cacheDirectory), Changed: false);
            }

            Directory.CreateDirectory(cacheDirectory);
            using var document = JsonDocument.Parse(manifest);

            foreach (JsonElement app in document.RootElement.GetProperty("apps").EnumerateArray())
            {
                string icon = app.GetProperty("icon").GetString() ?? "";
                if (icon.Length == 0 || !string.Equals(icon, Path.GetFileName(icon), StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Promo icon paths must be simple file names.");
                }

                byte[] iconBytes = await HttpClient.GetByteArrayAsync(new Uri(ManifestUri, icon));
                await WriteBytesAtomicallyAsync(Path.Combine(cacheDirectory, icon), iconBytes);
            }

            await WriteTextAtomicallyAsync(cachedManifestPath, manifest);
            return new RefreshResult(LoadApps(cacheDirectory), Changed: true);
        }
        catch
        {
            return new RefreshResult(new List<PromotedApp>(), Changed: false);
        }
    }

    /// <summary>Writes bytes through a unique temporary file, then replaces the destination.</summary>
    private static async Task WriteBytesAtomicallyAsync(string destination, byte[] content)
    {
        string temporaryPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, content);
            File.Move(temporaryPath, destination, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    /// <summary>Writes text through a unique temporary file, then replaces the destination.</summary>
    private static async Task WriteTextAtomicallyAsync(string destination, string content)
    {
        string temporaryPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath, content);
            File.Move(temporaryPath, destination, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    /// <summary>Loads and filters one local manifest and its colocated icons.</summary>
    private static List<PromotedApp> LoadApps(string directory)
    {
        var apps = new List<PromotedApp>();
        try
        {
            string jsonPath = Path.Combine(directory, "apps.json");
            if (!File.Exists(jsonPath))
            {
                return apps;
            }

            string? currentPfn = null;
            try { currentPfn = global::Windows.ApplicationModel.Package.Current.Id.FamilyName; }
            catch { /* unpackaged dev run - show all apps */ }

            // Read once, so every card uses the same language even if it changes mid-load.
            string wording = PromoLocalization.CurrentWording;

            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            foreach (var app in doc.RootElement.GetProperty("apps").EnumerateArray())
            {
                string pfn = app.GetProperty("packageFamilyName").GetString() ?? "";
                if (currentPfn != null && string.Equals(pfn, currentPfn, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string iconPath = Path.Combine(directory, app.GetProperty("icon").GetString() ?? "");
                apps.Add(new PromotedApp
                {
                    Destination = GetDestination(app),
                    // Manifest labels are English; known ones are translated, others pass through.
                    ActionLabel = PromoLocalization.Get(app.TryGetProperty("actionLabel", out var actionLabel)
                        ? actionLabel.GetString() ?? "Open"
                        : "View in Store"),
                    Name = app.GetProperty("name").GetString() ?? "",
                    Blurb = GetBlurb(app, wording),
                    Icon = File.Exists(iconPath) ? new BitmapImage(new Uri(iconPath)) : null,
                });
            }
        }
        catch { /* a broken promo page must never break the app */ }
        return apps;
    }

    /// <summary>
    /// Returns the app's description in <paramref name="wording"/>, one of the page's wording
    /// catalogs, from the manifest's <c>blurbs</c>. Falls back to the English <c>blurb</c> for
    /// en-US, for a missing or empty translation, and for manifests from before v2.2.0.
    /// </summary>
    private static string GetBlurb(JsonElement app, string wording)
    {
        if (app.TryGetProperty("blurbs", out JsonElement blurbs) &&
            blurbs.ValueKind == JsonValueKind.Object &&
            blurbs.TryGetProperty(wording, out JsonElement translated) &&
            translated.ValueKind == JsonValueKind.String)
        {
            string? text = translated.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return app.GetProperty("blurb").GetString() ?? "";
    }

    /// <summary>
    /// Reads the destination URI while retaining compatibility with manifests that only
    /// contain the original Microsoft Store product ID.
    /// </summary>
    private static string GetDestination(JsonElement app)
    {
        if (app.TryGetProperty("destination", out var destination))
        {
            return destination.GetString() ?? "";
        }

        if (app.TryGetProperty("id", out var productId))
        {
            return "ms-windows-store://pdp/?ProductId=" + productId.GetString();
        }

        return "";
    }

    /// <summary>Opens a promoted app's Store listing or website.</summary>
    private async void OpenDestination_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string destination ||
            !Uri.TryCreate(destination, UriKind.Absolute, out var uri))
        {
            return;
        }

        _ = await global::Windows.System.Launcher.LaunchUriAsync(uri);
    }
}
