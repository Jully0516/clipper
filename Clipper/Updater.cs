using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Clipper;

/// <summary>A newer release: its version, where its installer is, and what the installer must be (size and SHA-256).</summary>
public sealed record UpdateInfo(Version Version, string SetupUrl, long Size, string Sha256, string Page);

/// <summary>
/// Looks at the latest release of Clipper's GitHub repository for a newer version, and fetches
/// and starts its installer when asked. Only the public release list is read: nothing about
/// this PC or its settings is sent. The installer is started only when it is exactly the file
/// the release lists (same size, same SHA-256), and it still asks before installing.
/// </summary>
public static class Updater
{
    /// <summary>"owner/name" of the repository whose releases carry ClipperSetup.exe. Settings.UpdateRepo, when set, is used instead.</summary>
    public const string DefaultRepo = "Jully0516/clipper";

    /// <summary>For the automated check: an address that stands in for both https://api.github.com and https://github.com.</summary>
    private static string? TestBase => Environment.GetEnvironmentVariable("CLIPPER_UPDATE_TEST_BASE") is { Length: > 0 } test ? test.TrimEnd('/') : null;

    /// <summary>The newest one found so far, or null.</summary>
    public static UpdateInfo? Found { get; private set; }

    /// <summary>Raised (on any thread) when a newer version has been found.</summary>
    public static event Action? FoundChanged;

    public static string Repo(Settings settings)
    {
        string repo = string.IsNullOrWhiteSpace(settings.UpdateRepo) ? DefaultRepo : settings.UpdateRepo.Trim();
        return System.Text.RegularExpressions.Regex.IsMatch(repo, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$") ? repo : "";
    }

    private static HttpClient Client()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Clipper");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>The latest release if it is newer than this program and carries an installer; null otherwise (also when there is no repository or no connection).</summary>
    public static async Task<UpdateInfo?> CheckAsync(Settings settings, CancellationToken ct = default)
    {
        string repo = Repo(settings);
        if (repo.Length == 0) return null;
        try
        {
            using var http = Client();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            string json = await http.GetStringAsync($"{TestBase ?? "https://api.github.com"}/repos/{repo}/releases/latest", timeout.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
            if (!Version.TryParse(Installer.Version, out var mine) || version <= mine) return null;

            string prefix = $"{TestBase ?? "https://github.com"}/{repo}/releases/download/";
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                string name = asset.GetProperty("name").GetString() ?? "", url = asset.GetProperty("browser_download_url").GetString() ?? "";
                if (!name.StartsWith("ClipperSetup", StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                // Only a file of this repository's own releases, and only one the release gives a SHA-256 for.
                if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
                if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || digest.Length != 7 + 64) continue;
                string page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
                if (!page.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) page = $"https://github.com/{repo}/releases";
                var info = new UpdateInfo(version, url, asset.GetProperty("size").GetInt64(), digest[7..].ToLowerInvariant(), page);
                if (Found == null || Found.Version < info.Version)
                {
                    Found = info;
                    Log.Write($"update: version {version} is available");
                    try { FoundChanged?.Invoke(); } catch { /* a listener's trouble */ }
                }
                return info;
            }
            return null;
        }
        catch (Exception ex)
        {
            Log.Write($"update: not checked ({ex.GetType().Name})");
            return null;
        }
    }

    /// <summary>
    /// Fetches the release's installer into the temporary folder and checks it against the
    /// release's size and SHA-256. Returns the file; throws (with a message fit to show) and
    /// leaves nothing behind when it is not that file.
    /// </summary>
    public static async Task<string> FetchAsync(UpdateInfo info, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        if (info.Size <= 0 || info.Size > 500L * 1024 * 1024) throw new InvalidOperationException("설치 파일의 크기가 이상합니다.");
        string folder = Path.Combine(Path.GetTempPath(), "clipper-update");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"ClipperSetup-{info.Version}.exe"), part = file + ".part";
        try
        {
            using var http = Client();
            http.DefaultRequestHeaders.Accept.Clear();
            using var response = await http.GetAsync(info.SetupUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"설치 파일을 받지 못했습니다 (HTTP {(int)response.StatusCode}).");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            await using (var from = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var to = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var buffer = new byte[1 << 16];
                int read;
                while ((read = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    done += read;
                    if (done > info.Size) throw new InvalidOperationException("받은 설치 파일이 릴리스에 적힌 것보다 큽니다. 쓰지 않았습니다.");
                    hash.AppendData(buffer, 0, read);
                    await to.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    progress?.Report((done, info.Size));
                }
            }
            if (done != info.Size || Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != info.Sha256)
                throw new InvalidOperationException("받은 설치 파일이 릴리스에 적힌 확인값과 다릅니다. 쓰지 않았습니다.");
            File.Move(part, file, overwrite: true);
            return file;
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"설치 파일을 받지 못했습니다: {ex.Message}");
        }
        finally
        {
            try { File.Delete(part); } catch { /* removed next time */ }
        }
    }

    /// <summary>Starts a fetched installer; it asks before installing, then closes this Clipper and starts the new one.</summary>
    public static void Run(string setup) => Process.Start(new ProcessStartInfo(setup, "--install") { UseShellExecute = false });
}
