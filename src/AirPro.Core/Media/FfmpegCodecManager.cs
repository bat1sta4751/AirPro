using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AirPro.Core.Config;
using AirPro.Core.Diagnostics;

namespace AirPro.Core.Media;

/// <summary>
/// Manages user-space installation, SHA-256 verification, repair, and removal of FFmpeg GPL runtime DLLs.
/// </summary>
public static partial class FfmpegCodecManager
{
    public static string ManagedLibsDirectory => Path.Combine(AirProSettings.SettingsDirectory, "libs");
    public const string ArchiveFileName = "ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip";
    public const string ArchiveUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n8.1-latest-win64-gpl-shared-8.1.zip";
    public const string ChecksumsUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/checksums.sha256";

    public sealed record DependencyStatus(
        bool FfmpegAvailable,
        string FfmpegSource,
        bool IsManagedInstall,
        bool HasManagedDlls,
        string ManagedLibsDirectory,
        bool BonjourAvailable);

    [GeneratedRegex(@"^(avcodec|avutil|swresample)-\d+\.dll$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AllowedRuntimeDllRegex();

    [GeneratedRegex(@"^([0-9a-fA-F]{64})\s+\*?(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ChecksumLineRegex();

    public static DependencyStatus GetStatus()
    {
        bool ffmpegAvailable = FfmpegNative.IsAvailable;
        string ffmpegSource = FfmpegNative.LoadedSource;
        string managedDir = ManagedLibsDirectory;

        bool isManagedInstall = false;
        if (ffmpegAvailable && !string.IsNullOrEmpty(FfmpegNative.LoadedDirectory))
        {
            try
            {
                string loadedFull = Path.GetFullPath(FfmpegNative.LoadedDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string managedFull = Path.GetFullPath(managedDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                isManagedInstall = string.Equals(loadedFull, managedFull, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                isManagedInstall = false;
            }
        }

        bool hasManagedDlls = false;
        try
        {
            if (Directory.Exists(managedDir))
                hasManagedDlls = Directory.EnumerateFiles(managedDir, "avcodec-*.dll", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            hasManagedDlls = false;
        }

        bool bonjourAvailable = false;
        if (NativeLibrary.TryLoad("dnssd.dll", typeof(FfmpegCodecManager).Assembly, DllImportSearchPath.SafeDirectories, out nint dnssdHandle))
        {
            bonjourAvailable = true;
            NativeLibrary.Free(dnssdHandle);
        }

        return new DependencyStatus(
            ffmpegAvailable,
            ffmpegSource,
            isManagedInstall,
            hasManagedDlls,
            managedDir,
            bonjourAvailable);
    }

    public static string? ParseExpectedSha256(string checksumsText, string fileName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(fileName))
            return null;

        using var reader = new StringReader(checksumsText);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            var match = ChecksumLineRegex().Match(trimmed);
            if (!match.Success) continue;

            string hash = match.Groups[1].Value;
            string entryName = match.Groups[2].Value.Trim();
            if (string.Equals(entryName, fileName, StringComparison.OrdinalIgnoreCase))
                return hash.ToLowerInvariant();
        }

        return null;
    }

    public static bool IsAllowedRuntimeDll(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(".."))
            return false;

        return AllowedRuntimeDllRegex().IsMatch(fileName);
    }

    public static async Task InstallOrRepairAsync(
        Action? stopServerBeforeUnload,
        IProgress<(string Message, double Percent)>? progress = null,
        CancellationToken ct = default)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"AirPro-FFmpeg-{Guid.NewGuid():N}");
        string tempZipPath = Path.Combine(tempRoot, ArchiveFileName);
        string stagingDir = Path.Combine(tempRoot, "staging");

        try
        {
            Directory.CreateDirectory(tempRoot);
            Directory.CreateDirectory(stagingDir);

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AirPro/1.1.0");

            // 1. Fetch checksums
            progress?.Report(("Fetching SHA-256 checksums...", 2));
            string checksumsText = await http.GetStringAsync(ChecksumsUrl, ct).ConfigureAwait(false);
            string? expectedHash = ParseExpectedSha256(checksumsText, ArchiveFileName);
            if (string.IsNullOrEmpty(expectedHash))
                throw new InvalidDataException($"SHA-256 checksum entry for '{ArchiveFileName}' was not found.");

            // 2. Stream archive to temp zip (5-75%)
            progress?.Report(("Downloading FFmpeg runtime...", 5));
            using (var response = await http.GetAsync(ArchiveUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                long? totalBytes = response.Content.Headers.ContentLength;

                await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                long totalRead = 0;
                int bytesRead;
                int lastReportedPercent = 5;

                while ((bytesRead = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    totalRead += bytesRead;

                    if (totalBytes is > 0)
                    {
                        double pct = 5.0 + (70.0 * totalRead / totalBytes.Value);
                        int rounded = (int)pct;
                        if (rounded > lastReportedPercent)
                        {
                            lastReportedPercent = rounded;
                            double mbRead = totalRead / (1024.0 * 1024.0);
                            double mbTotal = totalBytes.Value / (1024.0 * 1024.0);
                            progress?.Report(($"Downloading FFmpeg runtime ({mbRead:F1} / {mbTotal:F1} MB)...", Math.Clamp(pct, 5, 75)));
                        }
                    }
                }
            }

            // 3. Verify SHA-256
            progress?.Report(("Verifying SHA-256 checksum...", 77));
            string actualHash;
            await using (var hashStream = new FileStream(tempZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                byte[] digest = await SHA256.HashDataAsync(hashStream, ct).ConfigureAwait(false);
                actualHash = Convert.ToHexStringLower(digest);
            }

            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"FFmpeg archive SHA-256 mismatch. Expected {expectedHash}, got {actualHash}.");

            // 4. Extract allowed runtime DLLs + top-level LICENSE* (80-90%)
            progress?.Report(("Extracting FFmpeg runtime libraries...", 80));
            string stagingFull = Path.GetFullPath(stagingDir) + Path.DirectorySeparatorChar;
            int extractedCount = 0;

            using (var archive = ZipFile.OpenRead(tempZipPath))
            {
                var candidates = archive.Entries
                    .Where(e => IsAllowedArchiveEntry(e.FullName))
                    .ToList();

                for (int i = 0; i < candidates.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = candidates[i];
                    string entryFileName = Path.GetFileName(entry.FullName);
                    string destPath = Path.GetFullPath(Path.Combine(stagingDir, entryFileName));

                    if (!destPath.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Refusing unsafe archive entry path: {entry.FullName}");

                    entry.ExtractToFile(destPath, overwrite: true);
                    extractedCount++;

                    double pct = 80.0 + (10.0 * (i + 1) / Math.Max(1, candidates.Count));
                    progress?.Report(($"Extracting {entryFileName}...", pct));
                }
            }

            if (extractedCount == 0)
                throw new InvalidDataException("No expected FFmpeg runtime DLLs were found in the downloaded archive.");

            // 5. Swap files into ManagedLibsDirectory and reload
            progress?.Report(("Installing FFmpeg runtime libraries...", 92));
            stopServerBeforeUnload?.Invoke();
            FfmpegNative.Unload();

            string targetDir = ManagedLibsDirectory;
            Directory.CreateDirectory(targetDir);

            DeleteManagedFiles(targetDir, includeLicense: false);

            foreach (string stagedFile in Directory.EnumerateFiles(stagingDir))
            {
                string destFile = Path.Combine(targetDir, Path.GetFileName(stagedFile));
                File.Move(stagedFile, destFile, overwrite: true);
            }

            progress?.Report(("Loading FFmpeg runtime libraries...", 97));
            FfmpegNative.Reload();

            if (!FfmpegNative.IsAvailable)
                throw new InvalidOperationException("FFmpeg libraries were extracted, but loading native codecs failed.");

            AirProLogger.Info("FFmpeg", $"Installed managed FFmpeg runtime to {targetDir} ({extractedCount} files).");
            progress?.Report(("FFmpeg runtime installed.", 100));
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    public static void UninstallManagedCodecs(Action? stopServerBeforeUnload)
    {
        stopServerBeforeUnload?.Invoke();
        FfmpegNative.Unload();

        string targetDir = ManagedLibsDirectory;
        if (Directory.Exists(targetDir))
        {
            DeleteManagedFiles(targetDir, includeLicense: true);

            try
            {
                if (!Directory.EnumerateFileSystemEntries(targetDir).Any())
                    Directory.Delete(targetDir, recursive: false);
            }
            catch (Exception ex)
            {
                AirProLogger.Warn("FFmpeg", $"Could not remove empty libs directory '{targetDir}': {ex.Message}");
            }
        }

        FfmpegNative.Reload();
        AirProLogger.Info("FFmpeg", "Removed managed FFmpeg runtime libraries.");
    }

    private static bool IsAllowedArchiveEntry(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName) || fullName.EndsWith('/') || fullName.EndsWith('\\'))
            return false;

        if (Path.IsPathRooted(fullName))
            return false;

        string[] segments = fullName.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s == ".."))
            return false;

        string fileName = segments[^1];
        if (IsAllowedRuntimeDll(fileName))
            return true;

        // Allow top-level LICENSE* text files (either root or directly under the archive's single top folder)
        if (segments.Length <= 2 && fileName.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static void DeleteManagedFiles(string targetDir, bool includeLicense)
    {
        string[] patterns = includeLicense
            ? new[] { "avcodec-*.dll", "avutil-*.dll", "swresample-*.dll", "LICENSE*" }
            : new[] { "avcodec-*.dll", "avutil-*.dll", "swresample-*.dll" };

        foreach (string pattern in patterns)
        {
            foreach (string file in Directory.EnumerateFiles(targetDir, pattern, SearchOption.TopDirectoryOnly))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex)
                {
                    AirProLogger.Warn("FFmpeg", $"Failed to delete '{file}': {ex.Message}");
                }
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            AirProLogger.Warn("FFmpeg", $"Failed to clean up temp directory '{path}': {ex.Message}");
        }
    }
}
