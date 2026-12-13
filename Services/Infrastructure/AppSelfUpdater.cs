using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Zapret2UI.Services.Network;

namespace Zapret2UI.Services.Infrastructure;

/// <summary>
/// The app's own update: asks this fork's GitHub releases for the newest version and prepares a
/// verified copy of the new exe next to the running one. The swap and the restart are done by
/// <see cref="App.ApplyUpdateAndRestart"/>; the file logic lives in <see cref="AppUpdateCore"/>.
///
/// <para>A release is published by the <c>.github/workflows/release.yml</c> workflow whenever the
/// <c>&lt;Version&gt;</c> in ZapretUI.csproj is raised on <c>main</c>: it attaches the zip, the exe and a
/// <c>SHA256SUMS.txt</c>. Nothing is installed without a matching SHA-256 — the exe runs as
/// administrator.</para>
/// </summary>
public sealed class AppSelfUpdater
{
    /// <summary>The GitHub repository whose releases this build updates from.</summary>
    public const string Repo = "prizm777/zapret-timoxa";

    public const string ReleasesPage = "https://github.com/" + Repo + "/releases/latest";
    private const string ApiLatest = "https://api.github.com/repos/" + Repo + "/releases/latest";

    private readonly HttpClient _http;

    public AppSelfUpdater()
    {
        // Same DoH-first client as the engine updater: survives an ISP that poisons the asset host's name.
        _http = DohHttp.Create(TimeSpan.FromSeconds(20));
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("zapret_timosha", UpdaterService.AppVersion));
    }

    /// <summary>The newest release, or null when it cannot be found (offline, blocked, no assets).</summary>
    public async Task<AppRelease?> FetchLatestAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ApiLatest);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return AppUpdateCore.ParseApiRelease(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // api.github.com is blocked on some networks where github.com is not — read the page instead.
            try { return await FetchLatestViaWebAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return null; }
        }
    }

    private async Task<AppRelease?> FetchLatestViaWebAsync(CancellationToken ct)
    {
        using var resp = await _http.GetAsync(ReleasesPage, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        string finalUrl = resp.RequestMessage?.RequestUri?.ToString() ?? "";
        int i = finalUrl.IndexOf("/tag/", StringComparison.Ordinal);
        if (i < 0) return null;
        string tag = Uri.UnescapeDataString(finalUrl[(i + 5)..].Trim('/'));
        if (tag.Length == 0) return null;

        string html = await _http.GetStringAsync(
            $"https://github.com/{Repo}/releases/expanded_assets/{Uri.EscapeDataString(tag)}", ct).ConfigureAwait(false);
        var links = Regex.Matches(html, "href=\"(/" + Regex.Escape(Repo) + "/releases/download/[^\"]+)\"")
            .Select(m => "https://github.com" + m.Groups[1].Value)
            .Distinct();
        return AppUpdateCore.ChooseFromLinks(tag, finalUrl, links);
    }

    /// <summary>
    /// Download, verify and unpack the release; returns the path of the new exe, placed next to the
    /// running one as <c>&lt;exe&gt;.new</c> so the swap is a same-folder rename. Throws with a message
    /// fit for the user on any failure — nothing is changed then.
    /// </summary>
    public async Task<string> PrepareAsync(AppRelease release, string currentExe,
        IProgress<double>? progress, CancellationToken ct)
    {
        AppPaths.EnsureBinCreated();
        // Staged under Program Files (administrators only), so the file cannot be swapped between its
        // checksum and its copy into place.
        string stage = Path.Combine(AppPaths.BinTempDir, "app-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string download = Path.Combine(stage, release.AssetName);
            await AppUpdateCore.DownloadAsync(_http, release.AssetUrl, download, release.Size, progress, ct)
                .ConfigureAwait(false);

            string expected = await AppUpdateCore.ResolveExpectedSha256Async(_http, release, ct).ConfigureAwait(false);
            string actual = AppUpdateCore.Sha256OfFile(download);
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Контрольная сумма обновления не совпала — файл повреждён или подменён. Обновление не установлено.");

            string stagedExe = Path.Combine(stage, AppUpdateCore.ExeName);
            if (release.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                AppUpdateCore.ExtractExe(download, stagedExe);
            else
                File.Move(download, stagedExe, overwrite: true);
            AppUpdateCore.CheckLooksLikeExe(stagedExe);

            string next = currentExe + ".new";
            File.Copy(stagedExe, next, overwrite: true);
            return next;
        }
        finally
        {
            SafeDelete.Directory(stage);
        }
    }
}
