using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Zapret2UI.Services.Infrastructure;

// Minimal test runner: no packages needed. Each test throws on failure.
var tests = new List<(string Name, Func<Task> Body)>
{
    ("версия из тега и сравнение", () => { VersionTests(); return Task.CompletedTask; }),
    ("разбор релиза из API: zip важнее exe, digest", () => { ApiReleaseTests(); return Task.CompletedTask; }),
    ("черновики и пре-релизы не предлагаются", () => { DraftTests(); return Task.CompletedTask; }),
    ("разбор ссылок со страницы github.com", () => { LinksTests(); return Task.CompletedTask; }),
    ("SHA256SUMS.txt", () => { ShaSumsTests(); return Task.CompletedTask; }),
    ("подмена exe, откат, очистка .old", () => { SwapTests(); return Task.CompletedTask; }),
    ("не-программа не устанавливается", () => { NotAnExeTests(); return Task.CompletedTask; }),
    ("сквозной: релиз → скачать → проверить → распаковать → подменить", EndToEndAsync),
    ("сквозной: подменённый файл отвергается", TamperedAsync),
    ("сквозной: без контрольной суммы не ставится", NoChecksumAsync),
};

int failed = 0;
foreach (var (name, body) in tests)
{
    try { await body(); Console.WriteLine($"  OK    {name}"); }
    catch (Exception ex) { failed++; Console.WriteLine($"  FAIL  {name}: {ex.Message}"); }
}
Console.WriteLine(failed == 0 ? $"Все {tests.Count} тестов пройдены." : $"Провалено: {failed} из {tests.Count}.");
return failed == 0 ? 0 : 1;

// ---------------------------------------------------------------------------------------------------

static void Check(bool cond, string what) { if (!cond) throw new Exception(what); }

static void Throws<T>(Action a, string what) where T : Exception
{
    try { a(); } catch (T) { return; }
    throw new Exception("ожидалось исключение: " + what);
}

static async Task ThrowsAsync<T>(Func<Task> a, string what) where T : Exception
{
    try { await a(); } catch (T) { return; }
    throw new Exception("ожидалось исключение: " + what);
}

static void VersionTests()
{
    Check(AppUpdateCore.ParseTagVersion("v2.1.0") == new Version(2, 1, 0), "v2.1.0");
    Check(AppUpdateCore.ParseTagVersion("zapret_timosha-1.4") == new Version(1, 4, 0), "1.4 → 1.4.0");
    Check(AppUpdateCore.ParseTagVersion("latest") is null, "тег без версии");
    Check(AppUpdateCore.IsNewer(new Version(2, 0, 1), "2.0.0"), "2.0.1 > 2.0.0");
    Check(!AppUpdateCore.IsNewer(new Version(2, 0, 0), "2.0.0"), "2.0.0 == 2.0.0");
    Check(!AppUpdateCore.IsNewer(new Version(2, 0), "2.0.0"), "2.0 == 2.0.0");
    Check(!AppUpdateCore.IsNewer(new Version(1, 9, 9), "2.0.0"), "1.9.9 < 2.0.0");
    Check(AppUpdateCore.IsNewer(new Version(10, 0, 0), "9.9.9"), "числа, не строки");
}

static string ReleaseJson(bool draft = false, bool pre = false, bool withZip = true, string? zipDigest = null) => $$"""
{
  "tag_name": "v2.1.0", "html_url": "https://github.com/x/y/releases/tag/v2.1.0",
  "draft": {{(draft ? "true" : "false")}}, "prerelease": {{(pre ? "true" : "false")}},
  "assets": [
    { "name": "zapret_timosha.exe", "size": 190000000, "browser_download_url": "https://example/zapret_timosha.exe",
      "digest": "sha256:{{new string('a', 64)}}" },
    {{(withZip ? $$"""{ "name": "zapret_timosha-v2.1.0.zip", "size": 75000000, "browser_download_url": "https://example/zapret_timosha-v2.1.0.zip" {{(zipDigest is null ? "" : $", \"digest\": \"sha256:{zipDigest}\"")}} },""" : "")}}
    { "name": "SHA256SUMS.txt", "size": 200, "browser_download_url": "https://example/SHA256SUMS.txt" }
  ]
}
""";

static void ApiReleaseTests()
{
    var r = AppUpdateCore.ParseApiRelease(ReleaseJson(zipDigest: new string('B', 64)))
            ?? throw new Exception("релиз не разобран");
    Check(r.Version == new Version(2, 1, 0), "версия");
    Check(r.AssetName == "zapret_timosha-v2.1.0.zip", "выбран zip: " + r.AssetName);
    Check(r.Size == 75000000, "размер");
    Check(r.Sha256 == new string('b', 64), "digest приведён к нижнему регистру");
    Check(r.Sha256SumsUrl == "https://example/SHA256SUMS.txt", "SHA256SUMS");

    var noZip = AppUpdateCore.ParseApiRelease(ReleaseJson(withZip: false))!;
    Check(noZip.AssetName == "zapret_timosha.exe", "без zip берётся exe");
    Check(noZip.Sha256 == new string('a', 64), "digest exe");

    Check(AppUpdateCore.ParseApiRelease("""{"tag_name":"v3.0.0","assets":[{"name":"notes.txt","browser_download_url":"u"}]}""") is null,
        "релиз без программы не предлагается");
}

static void DraftTests()
{
    Check(AppUpdateCore.ParseApiRelease(ReleaseJson(draft: true)) is null, "draft");
    Check(AppUpdateCore.ParseApiRelease(ReleaseJson(pre: true)) is null, "prerelease");
}

static void LinksTests()
{
    var r = AppUpdateCore.ChooseFromLinks("v2.2.0", "https://github.com/x/y/releases/tag/v2.2.0", new[]
    {
        "https://github.com/x/y/releases/download/v2.2.0/zapret_timosha.exe",
        "https://github.com/x/y/releases/download/v2.2.0/zapret_timosha-v2.2.0.zip",
        "https://github.com/x/y/releases/download/v2.2.0/SHA256SUMS.txt",
    })!;
    Check(r.AssetName == "zapret_timosha-v2.2.0.zip", "zip со страницы");
    Check(r.Sha256 is null && r.Sha256SumsUrl!.EndsWith("SHA256SUMS.txt"), "сумма — из SHA256SUMS");
}

static void ShaSumsTests()
{
    string h1 = new string('1', 64), h2 = new string('C', 64);
    string text = $"{h1}  zapret_timosha.exe\r\n{h2} *dist/zapret_timosha-v2.1.0.zip\nмусор\n";
    Check(AppUpdateCore.FindInSha256Sums(text, "zapret_timosha.exe") == h1, "exe");
    Check(AppUpdateCore.FindInSha256Sums(text, "zapret_timosha-v2.1.0.zip") == h2.ToLowerInvariant(), "zip с путём и *");
    Check(AppUpdateCore.FindInSha256Sums(text, "other.zip") is null, "нет в списке");
}

static string NewTempDir()
{
    string d = Path.Combine(Path.GetTempPath(), "updcore-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(d);
    return d;
}

static byte[] FakeExe(string marker)
{
    var bytes = new byte[1_200_000];
    bytes[0] = (byte)'M'; bytes[1] = (byte)'Z';
    Encoding.ASCII.GetBytes(marker).CopyTo(bytes, 2);
    return bytes;
}

static string Marker(string path)
{
    var b = File.ReadAllBytes(path);
    return Encoding.ASCII.GetString(b, 2, 3);
}

static void SwapTests()
{
    string dir = NewTempDir();
    try
    {
        string exe = Path.Combine(dir, AppUpdateCore.ExeName);
        string next = exe + ".new";
        File.WriteAllBytes(exe, FakeExe("OLD"));
        File.WriteAllBytes(next, FakeExe("NEW"));
        File.WriteAllBytes(exe + ".old", FakeExe("ANC"));   // a leftover from an earlier update

        AppUpdateCore.SwapExecutable(exe, next);
        Check(Marker(exe) == "NEW", "новая версия на месте");
        Check(Marker(exe + ".old") == "OLD", "старая сохранена как .old");
        Check(!File.Exists(next), ".new убран");

        AppUpdateCore.RollBack(exe);
        Check(Marker(exe) == "OLD", "откат вернул старую");
        Check(!File.Exists(exe + ".old"), "после отката .old нет");

        File.WriteAllBytes(next, FakeExe("NEW"));
        AppUpdateCore.SwapExecutable(exe, next);
        AppUpdateCore.CleanupAfterUpdate(exe);
        Check(!File.Exists(exe + ".old") && Marker(exe) == "NEW", "очистка после перезапуска");

        // A failing swap (the new file is missing) must leave the current exe where it was.
        Throws<FileNotFoundException>(() => AppUpdateCore.SwapExecutable(exe, Path.Combine(dir, "missing.new")),
            "нет нового файла");
        Check(File.Exists(exe) && Marker(exe) == "NEW", "при сбое программа осталась на месте");
    }
    finally { Directory.Delete(dir, true); }
}

static void NotAnExeTests()
{
    string dir = NewTempDir();
    try
    {
        string html = Path.Combine(dir, "a.exe");
        File.WriteAllText(html, "<html>" + new string(' ', 2_000_000) + "</html>");
        Throws<InvalidDataException>(() => AppUpdateCore.CheckLooksLikeExe(html), "HTML вместо программы");
        string tiny = Path.Combine(dir, "b.exe");
        File.WriteAllBytes(tiny, new byte[] { (byte)'M', (byte)'Z', 0 });
        Throws<InvalidDataException>(() => AppUpdateCore.CheckLooksLikeExe(tiny), "слишком маленький файл");
        string ok = Path.Combine(dir, "c.exe");
        File.WriteAllBytes(ok, FakeExe("YES"));
        AppUpdateCore.CheckLooksLikeExe(ok);
    }
    finally { Directory.Delete(dir, true); }
}

// ---- end to end against a local fake «GitHub» -----------------------------------------------------

static async Task EndToEndAsync() => await RunServerCase(tamper: false, sums: true, expectOk: true);
static async Task TamperedAsync() => await RunServerCase(tamper: true, sums: true, expectOk: false);
static async Task NoChecksumAsync() => await RunServerCase(tamper: false, sums: false, expectOk: false);

static async Task RunServerCase(bool tamper, bool sums, bool expectOk)
{
    string dir = NewTempDir();
    try
    {
        // The release zip, built the way the workflow builds it.
        string zipPath = Path.Combine(dir, "release.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("zapret_timosha/" + AppUpdateCore.ExeName);
            await using var s = e.Open();
            await s.WriteAsync(FakeExe("NEW"));
        }
        byte[] zipBytes = await File.ReadAllBytesAsync(zipPath);
        string zipSha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        if (tamper) zipBytes[^10] ^= 0xFF;   // what arrives is not what was published

        int port = FreePort();
        string baseUrl = $"http://127.0.0.1:{port}/";
        string releaseJson = $$"""
        { "tag_name": "v9.9.9", "html_url": "{{baseUrl}}page", "assets": [
          { "name": "zapret_timosha-v9.9.9.zip", "size": {{zipBytes.Length}}, "browser_download_url": "{{baseUrl}}zip" }
          {{(sums ? $", {{ \"name\": \"SHA256SUMS.txt\", \"browser_download_url\": \"{baseUrl}sums\" }}" : "")}}
        ]}
        """;
        string sumsText = $"{zipSha}  zapret_timosha-v9.9.9.zip\n";

        using var listener = new HttpListener();
        listener.Prefixes.Add(baseUrl);
        listener.Start();
        using var stop = new CancellationTokenSource();
        var serve = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { break; }
                byte[] body = ctx.Request.Url!.AbsolutePath switch
                {
                    "/latest" => Encoding.UTF8.GetBytes(releaseJson),
                    "/zip" => zipBytes,
                    "/sums" => Encoding.UTF8.GetBytes(sumsText),
                    _ => Array.Empty<byte>(),
                };
                ctx.Response.StatusCode = body.Length == 0 ? 404 : 200;
                ctx.Response.ContentLength64 = body.Length;
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        string exe = Path.Combine(dir, AppUpdateCore.ExeName);
        await File.WriteAllBytesAsync(exe, FakeExe("OLD"));

        // The same steps AppSelfUpdater.PrepareAsync + App.ApplyUpdateAndRestart take.
        async Task Update()
        {
            var release = AppUpdateCore.ParseApiRelease(await http.GetStringAsync(baseUrl + "latest"))
                          ?? throw new Exception("релиз не разобран");
            Check(AppUpdateCore.IsNewer(release.Version, "2.0.0"), "новее текущей");
            string download = Path.Combine(dir, release.AssetName);
            var reports = new List<double>();
            await AppUpdateCore.DownloadAsync(http, release.AssetUrl, download, release.Size,
                new SyncProgress(reports.Add), CancellationToken.None);
            Check(reports.Count > 0 && reports[^1] == 1.0, "прогресс дошёл до 100%");
            string expected = await AppUpdateCore.ResolveExpectedSha256Async(http, release, CancellationToken.None);
            if (AppUpdateCore.Sha256OfFile(download) != expected)
                throw new InvalidDataException("контрольная сумма не совпала");
            string staged = Path.Combine(dir, "staged.exe");
            AppUpdateCore.ExtractExe(download, staged);
            AppUpdateCore.CheckLooksLikeExe(staged);
            File.Copy(staged, exe + ".new", overwrite: true);
            AppUpdateCore.SwapExecutable(exe, exe + ".new");
        }

        if (expectOk)
        {
            await Update();
            Check(Marker(exe) == "NEW", "установлена новая версия");
            AppUpdateCore.CleanupAfterUpdate(exe);
            Check(!File.Exists(exe + ".old"), ".old удалён");
        }
        else
        {
            await ThrowsAsync<InvalidDataException>(Update, tamper ? "подменённый файл" : "нет контрольной суммы");
            Check(Marker(exe) == "OLD", "старая версия не тронута");
            Check(!File.Exists(exe + ".old") && !File.Exists(exe + ".new"), "ничего лишнего не осталось");
        }

        stop.Cancel();
        listener.Stop();
        try { await serve; } catch { }
    }
    finally { Directory.Delete(dir, true); }
}

static int FreePort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    int p = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}

sealed class SyncProgress(Action<double> report) : IProgress<double>
{
    public void Report(double value) => report(value);
}
