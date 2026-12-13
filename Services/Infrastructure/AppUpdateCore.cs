using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Zapret2UI.Services.Infrastructure;

/// <summary>One release of this app, as the updater needs it.</summary>
/// <param name="Tag">The release tag, e.g. <c>v2.0.0</c>.</param>
/// <param name="Version">The numeric version pulled out of the tag.</param>
/// <param name="PageUrl">The release page, for the manual fallback.</param>
/// <param name="AssetUrl">The file to download: the zip with the exe inside, or the bare exe.</param>
/// <param name="AssetName">That file's name.</param>
/// <param name="Size">Its size in bytes, 0 when unknown.</param>
/// <param name="Sha256">Its SHA-256 (lowercase hex) when GitHub reported one with the asset.</param>
/// <param name="Sha256SumsUrl">A <c>SHA256SUMS.txt</c> asset, when the release has one.</param>
public sealed record AppRelease(
    string Tag, Version Version, string PageUrl,
    string AssetUrl, string AssetName, long Size,
    string? Sha256, string? Sha256SumsUrl);

/// <summary>
/// The parts of the app's self-update that are plain logic: reading a release, choosing the file,
/// checking it, and swapping the running exe for the new one. No WPF and no Windows-only calls here, so
/// the test project (tests/UpdateCore.Tests) runs all of it on any OS.
///
/// <para>How the swap works: Windows will not let a running exe be overwritten or deleted, but it does
/// let it be RENAMED. So the running file becomes <c>&lt;exe&gt;.old</c>, the verified new file takes its
/// name, the new copy is started, and this one exits. The new copy deletes the <c>.old</c> on its next
/// start (<see cref="CleanupAfterUpdate"/>). If anything fails half-way, the old file is put back.</para>
/// </summary>
public static class AppUpdateCore
{
    /// <summary>File name of the app inside a release (and of the bare-exe asset).</summary>
    public const string ExeName = "zapret_timosha.exe";

    /// <summary>The checksum list the release workflow attaches next to the assets.</summary>
    public const string Sha256SumsName = "SHA256SUMS.txt";

    /// <summary>Pull the numeric version out of a tag: <c>v2.0.0</c>, <c>zapret_timosha-2.0.0</c>…</summary>
    public static Version? ParseTagVersion(string? tag)
    {
        var m = Regex.Match(tag ?? "", @"\d+(?:\.\d+){1,3}");
        return m.Success && Version.TryParse(m.Value, out var v) ? Normalize(v) : null;
    }

    /// <summary>True when <paramref name="latest"/> is newer than <paramref name="current"/>
    /// (both as "1.2.3"; missing parts count as 0, so "2.0" equals "2.0.0").</summary>
    public static bool IsNewer(Version latest, string current) =>
        Version.TryParse(current, out var cur) && Normalize(latest) > Normalize(cur);

    private static Version Normalize(Version v) =>
        new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    /// <summary>
    /// Read GitHub's <c>releases/latest</c> JSON. The zip is preferred over the bare exe: the exe is
    /// stored uncompressed (on purpose — see the csproj) and is more than twice the size of the zip.
    /// Returns null when the release has neither.
    /// </summary>
    public static AppRelease? ParseApiRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;

        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        var version = ParseTagVersion(tag);
        if (version is null) return null;
        string page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";

        var assets = new List<(string Name, string Url, long Size, string? Sha)>();
        if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                long size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz) ? sz : 0;
                // GitHub fills «digest» («sha256:<hex>») for every asset uploaded since mid-2025.
                string? sha = null;
                if (a.TryGetProperty("digest", out var dg) && dg.GetString() is { } dig
                    && dig.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    sha = NormalizeHash(dig["sha256:".Length..]);
                if (name.Length > 0 && url.Length > 0) assets.Add((name, url, size, sha));
            }
        }
        return Choose(tag, version, page, assets.Select(a => (a.Name, a.Url, a.Size, a.Sha)));
    }

    /// <summary>The same choice from a plain list of download links (the github.com page scrape used when
    /// api.github.com is blocked). No sizes and no digests there: the checksum then has to come from
    /// <see cref="Sha256SumsName"/>.</summary>
    public static AppRelease? ChooseFromLinks(string tag, string pageUrl, IEnumerable<string> downloadUrls)
    {
        var version = ParseTagVersion(tag);
        if (version is null) return null;
        return Choose(tag, version, pageUrl,
            downloadUrls.Select(u => (Uri.UnescapeDataString(u[(u.LastIndexOf('/') + 1)..]), u, 0L, (string?)null)));
    }

    private static AppRelease? Choose(string tag, Version version, string page,
        IEnumerable<(string Name, string Url, long Size, string? Sha)> assets)
    {
        var list = assets.ToList();
        string? sums = list.FirstOrDefault(a => a.Name.Equals(Sha256SumsName, StringComparison.OrdinalIgnoreCase)).Url;

        var zip = list.FirstOrDefault(a =>
            a.Name.StartsWith("zapret_timosha", StringComparison.OrdinalIgnoreCase) &&
            a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        var exe = list.FirstOrDefault(a => a.Name.Equals(ExeName, StringComparison.OrdinalIgnoreCase));
        var pick = zip.Url is not null ? zip : exe;
        if (pick.Url is null) return null;

        return new AppRelease(tag, version, page, pick.Url, pick.Name, pick.Size, pick.Sha, sums);
    }

    /// <summary>Find <paramref name="fileName"/> in a <c>sha256sum</c>-style list
    /// (<c>&lt;64 hex&gt;␠␠[*]&lt;name&gt;</c> per line). Null when it is not listed.</summary>
    public static string? FindInSha256Sums(string text, string fileName)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length < 66 || line[64] != ' ') continue;
            string hash = line[..64];
            string name = line[64..].TrimStart(' ', '*').Trim();
            name = name[(Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\')) + 1)..];
            if (name.Equals(fileName, StringComparison.OrdinalIgnoreCase) && IsHex64(hash))
                return hash.ToLowerInvariant();
        }
        return null;
    }

    public static string Sha256OfFile(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string? NormalizeHash(string h)
    {
        h = h.Trim().ToLowerInvariant();
        return IsHex64(h) ? h : null;
    }

    private static bool IsHex64(string h) => h.Length == 64 && h.All(Uri.IsHexDigit);

    /// <summary>Stream <paramref name="url"/> to <paramref name="dest"/>, reporting 0…1.</summary>
    public static async Task DownloadAsync(HttpClient http, string url, string dest, long knownSize,
        IProgress<double>? progress, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? knownSize;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        var buf = new byte[1 << 16];
        long read = 0;
        int n;
        double lastReported = -1;
        while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            read += n;
            if (total > 0)
            {
                double f = Math.Clamp((double)read / total, 0, 1);
                if (f - lastReported >= 0.01 || f >= 1) { lastReported = f; progress?.Report(f); }
            }
        }
    }

    /// <summary>
    /// Get the checksum the download must match: GitHub's own digest if it gave one, else the line for
    /// this file in <see cref="Sha256SumsName"/>. Throws when there is none — an exe that runs as
    /// administrator is never installed unchecked.
    /// </summary>
    public static async Task<string> ResolveExpectedSha256Async(HttpClient http, AppRelease release, CancellationToken ct)
    {
        if (release.Sha256 is { } known) return known;
        if (release.Sha256SumsUrl is not null)
        {
            string text = await http.GetStringAsync(release.Sha256SumsUrl, ct).ConfigureAwait(false);
            if (FindInSha256Sums(text, release.AssetName) is { } listed) return listed;
        }
        throw new InvalidDataException(
            $"У релиза {release.Tag} нет контрольной суммы для {release.AssetName} — обновление не установлено.");
    }

    /// <summary>Take the new exe out of a downloaded release zip (at any depth inside it).</summary>
    public static void ExtractExe(string zipPath, string destExe)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e => e.Name.Equals(ExeName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"В архиве нет {ExeName}.");
        entry.ExtractToFile(destExe, overwrite: true);
    }

    /// <summary>Sanity check of a new exe before it replaces the running one: it must be a Windows PE
    /// file ("MZ") of a plausible size, so a captive-portal HTML page can never be installed.</summary>
    public static void CheckLooksLikeExe(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 1_000_000)
            throw new InvalidDataException("Скачанный файл слишком мал — это не программа.");
        Span<byte> head = stackalloc byte[2];
        using var fs = File.OpenRead(path);
        if (fs.Read(head) != 2 || head[0] != (byte)'M' || head[1] != (byte)'Z')
            throw new InvalidDataException("Скачанный файл не является программой Windows.");
    }

    public static string BackupPath(string exe) => exe + ".old";

    /// <summary>
    /// Put <paramref name="newExe"/> where <paramref name="currentExe"/> is, keeping the current file as
    /// <see cref="BackupPath"/>. On any failure the original is restored and the exception rethrown.
    /// </summary>
    public static void SwapExecutable(string currentExe, string newExe)
    {
        string backup = BackupPath(currentExe);
        if (File.Exists(backup)) File.Delete(backup);   // a leftover of an earlier update
        File.Move(currentExe, backup);
        try
        {
            File.Move(newExe, currentExe);
        }
        catch
        {
            try
            {
                if (File.Exists(currentExe)) File.Delete(currentExe);   // a half-written copy
                File.Move(backup, currentExe);
            }
            catch { /* nothing more to do */ }
            throw;
        }
    }

    /// <summary>Undo <see cref="SwapExecutable"/> — used when the new copy could not be started.</summary>
    public static void RollBack(string currentExe)
    {
        string backup = BackupPath(currentExe);
        if (!File.Exists(backup)) return;
        if (File.Exists(currentExe)) File.Delete(currentExe);
        File.Move(backup, currentExe);
    }

    /// <summary>Delete what an update leaves next to the exe: the previous version (<c>.old</c>) and a
    /// staged copy that was never swapped in (<c>.new</c>). Called on every start — two existence checks
    /// when there is nothing to do. The <c>.old</c> is retried briefly: the previous process may still
    /// be releasing its file.</summary>
    public static void CleanupAfterUpdate(string currentExe)
    {
        // A staged copy left by an update that never got as far as the swap.
        try { if (File.Exists(currentExe + ".new")) File.Delete(currentExe + ".new"); } catch { /* next time */ }
        string backup = BackupPath(currentExe);
        for (int i = 0; i < 10 && File.Exists(backup); i++)
        {
            try { File.Delete(backup); }
            catch { Thread.Sleep(300); }
        }
    }
}
