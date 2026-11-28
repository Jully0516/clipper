namespace Clipper;

public static class FfmpegLocator
{
    public static string? Find(Settings settings)
    {
        foreach (var candidate in Candidates(settings))
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate)) return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }
        return null;
    }

    private static IEnumerable<string?> Candidates(Settings settings)
    {
        yield return settings.FfmpegPath;
        yield return Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        yield return Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
        yield return FfmpegSetup.Program; // the copy Clipper fetched for itself

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            yield return Path.Combine(dir.Trim().Trim('"'), "ffmpeg.exe");

        // winget installs: a shim in Links, or the package folder itself.
        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet");
        yield return Path.Combine(winget, "Links", "ffmpeg.exe");

        var packages = Path.Combine(winget, "Packages");
        if (Directory.Exists(packages))
        {
            IEnumerable<string> found = [];
            try
            {
                found = Directory.EnumerateDirectories(packages, "*FFmpeg*")
                    .SelectMany(d => Directory.EnumerateFiles(d, "ffmpeg.exe", SearchOption.AllDirectories))
                    .ToList();
            }
            catch
            {
                // Unreadable package folder: fall through to "not found".
            }
            foreach (var f in found) yield return f;
        }
    }
}
