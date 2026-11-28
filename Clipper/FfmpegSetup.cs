using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace Clipper;

/// <summary>
/// Gets ffmpeg for a PC that has none: downloads the published Windows build, checks it against
/// the checksum published beside it, and unpacks ffmpeg.exe and ffprobe.exe into Clipper's own
/// data folder (where <see cref="FfmpegLocator"/> looks). Nothing is installed system-wide.
/// </summary>
public static class FfmpegSetup
{
    /// <summary>The "essentials" release build from gyan.dev (the same builds winget's Gyan.FFmpeg installs). Its SHA-256 is at this address + ".sha256".</summary>
    public const string Source = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    private const long MaxBytes = 600L * 1024 * 1024;

    /// <summary>For the automated check: fetch from this address instead.</summary>
    private static string Address => Environment.GetEnvironmentVariable("CLIPPER_FFMPEG_TEST_URL") is { Length: > 0 } test ? test : Source;

    public static string Folder => Path.Combine(Settings.AppDataDir, "ffmpeg");

    public static string Program => Path.Combine(Folder, "ffmpeg.exe");

    /// <summary>
    /// Downloads, checks and unpacks ffmpeg; returns the path of ffmpeg.exe. Throws (with a
    /// message fit to show) when anything is not as it should be, leaving nothing half-done behind.
    /// </summary>
    /// <param name="progress">Bytes received so far and the total (0 when the server does not say).</param>
    public static async Task<string> GetAsync(IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        string zip = Path.Combine(Folder, "download.zip.part");
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Clipper");
        try
        {
            string expected;
            try
            {
                string text = await http.GetStringAsync(Address + ".sha256", ct).ConfigureAwait(false);
                expected = new string(text.Trim().TakeWhile(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException($"ffmpeg를 받을 곳에 연결하지 못했습니다: {ex.Message}");
            }
            if (expected.Length != 64) throw new InvalidOperationException("받을 파일의 확인값(SHA-256)을 읽지 못했습니다.");

            string actual;
            using (var response = await http.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"ffmpeg를 받지 못했습니다 (HTTP {(int)response.StatusCode}).");
                long total = response.Content.Headers.ContentLength ?? 0;
                if (total > MaxBytes) throw new InvalidOperationException("받을 파일이 예상보다 너무 큽니다.");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var from = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var to = new FileStream(zip, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    var buffer = new byte[1 << 16];
                    long done = 0;
                    int read;
                    while ((read = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        done += read;
                        if (done > MaxBytes) throw new InvalidOperationException("받을 파일이 예상보다 너무 큽니다.");
                        hash.AppendData(buffer, 0, read);
                        await to.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        progress?.Report((done, total));
                    }
                }
                actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
            if (actual != expected) throw new InvalidOperationException("받은 파일이 게시된 확인값과 다릅니다. 손상됐거나 바뀐 파일이어서 쓰지 않았습니다.");

            // Only the two programs are taken out, whatever folder the archive keeps them in.
            int found = 0;
            using (var archive = ZipFile.OpenRead(zip))
            {
                foreach (string name in new[] { "ffmpeg.exe", "ffprobe.exe" })
                {
                    var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                                                                     e.FullName.Replace('\\', '/').Contains("bin/", StringComparison.OrdinalIgnoreCase))
                                ?? archive.Entries.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (entry == null) continue;
                    string part = Path.Combine(Folder, name + ".part");
                    entry.ExtractToFile(part, overwrite: true);
                    File.Move(part, Path.Combine(Folder, name), overwrite: true);
                    found++;
                }
            }
            if (found == 0 || !File.Exists(Program)) throw new InvalidOperationException("받은 파일 안에 ffmpeg.exe가 없습니다.");

            if (!await RunsAsync(Program).ConfigureAwait(false))
            {
                try { File.Delete(Program); } catch { /* left for the next try to replace */ }
                throw new InvalidOperationException("받은 ffmpeg가 실행되지 않습니다.");
            }
            Log.Write($"ffmpeg set up in the data folder ({found} programs, {new FileInfo(Program).Length / 1048576} MB)");
            return Program;
        }
        finally
        {
            try { File.Delete(zip); } catch { /* removed on the next try */ }
            foreach (string part in Directory.EnumerateFiles(Folder, "*.part"))
            {
                try { File.Delete(part); } catch { /* same */ }
            }
        }
    }

    private static async Task<bool> RunsAsync(string ffmpeg)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpeg, "-hide_banner -version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            string first = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await proc.WaitForExitAsync().ConfigureAwait(false);
            return proc.ExitCode == 0 && first.StartsWith("ffmpeg version", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
