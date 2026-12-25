using SuperSFTP.Core.Config;
using System.Reflection;
using System.Text.Json;

namespace SuperSFTP.Core;

public sealed record Release(Version Version, string Page, string Notes);

/// <summary>Asks the address built into the program for the newest release.</summary>
/// <remarks>
/// The answer has the form of GitHub's "releases/latest". The address comes from the build property UpdateFeed; without
/// one there is nothing to ask, and the program does not mention updates. Nothing about the user is sent.
/// </remarks>
public static class UpdateChecker
{
    public static string Feed { get; } = typeof(UpdateChecker).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "UpdateFeed")?.Value ?? "";
    public static Version Current { get; } = Trim(typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0));

    private static Version Trim(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    // IsLoopback alone is also true for file addresses.
    private static bool IsSafe(Uri uri) => uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    /// <summary>The newest release, or null when the running one is as new.</summary>
    public static async Task<Release?> CheckAsync(string feed, Version current, CancellationToken ct = default)
    {
        var address = new Uri(feed);
        if (!IsSafe(address)) throw new FormatException("The update address must use HTTPS.");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SuperSFTP");
        try
        {
            using var document = JsonDocument.Parse(await http.GetStringAsync(address, ct).ConfigureAwait(false));
            var root = document.RootElement;
            string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
            if (!Version.TryParse(Text("tag_name").TrimStart('v', 'V'), out var version)) throw new FormatException("The update server sent no version number.");
            var page = Text("html_url");
            // The page is opened in the browser, so it must not be anything else than a web page.
            if (!Uri.TryCreate(page, UriKind.Absolute, out var link) || !IsSafe(link)) throw new FormatException("The update server sent no valid page.");
            return Trim(version) > Trim(current) ? new Release(Trim(version), page, Text("body")) : null;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested) { throw new IOException(L.F($"The update server could not be read. {e.Message}"), e); }
    }
}
