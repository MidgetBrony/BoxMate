using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;

namespace BoxMate.Services;

internal sealed class SelfUpdateLog(Guid attemptId)
{
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BoxMate", "Logs");
    private string LogPath => Path.Combine(LogDirectory, $"update-{attemptId:N}.log");
    private const long MaxReportBytes = 8192;

    internal static SelfUpdateLog FromStaging(string sourceDirectory)
    {
        // Keep the existing five-argument helper protocol: the final part of the
        // staging folder name already identifies the update across both processes.
        var stagingName = Path.GetFileName(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(sourceDirectory))) ?? "";
        return new SelfUpdateLog(Guid.TryParseExact(stagingName.Split('-').Last(), "N", out var id) ? id : Guid.NewGuid());
    }

    internal void Begin(string currentVersion, string targetVersion) =>
        Write("Started", $"BoxMate {SafeVersion(currentVersion)} -> {SafeVersion(targetVersion)}; " +
            $"{(OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "Other")} " +
            $"{RuntimeInformation.ProcessArchitecture}");

    internal void Step(string stage) => Write("Stage", stage);
    internal void Complete() => Write("Complete", "Updated executable launched.");
    internal void Fail(string stage, Exception error) => Write("Failed", DescribeFailure(stage, error));
    internal void Cancel(string stage) => Write("Cancelled", stage);

    internal static string DescribeFailure(string stage, Exception error)
    {
        // Do not record exception messages/stacks, URLs, paths, or credentials.
        var httpStatus = error is HttpRequestException { StatusCode: { } status } ? $"; HTTP {(int)status}" : "";
        var nativeError = error is Win32Exception native ? $"; OS error {native.NativeErrorCode}" : "";
        return $"{stage}: {error.GetType().Name} (0x{error.HResult:X8}{httpStatus}{nativeError})";
    }

    internal static UpdateFailureReport? ReadLatestFailure()
    {
        try
        {
            if (!Directory.Exists(LogDirectory)) return null;
            var latest = new DirectoryInfo(LogDirectory).EnumerateFiles("update-*.log")
                .Where(file => file.Name.Length == 43 &&
                    Guid.TryParseExact(file.Name.AsSpan(7, 32), "N", out _))
                .OrderByDescending(file => file.CreationTimeUtc)
                .ThenByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();
            return latest is null ? null : ReadFailure(latest);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal UpdateFailureReport? ReadFailure() => ReadFailure(new FileInfo(LogPath));

    private static UpdateFailureReport? ReadFailure(FileInfo file)
    {
        try
        {
            if (!file.Exists || file.Length > MaxReportBytes) return null;
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var log = reader.ReadToEnd();
            var lastLine = log.TrimEnd().Split('\n').Last();
            var status = lastLine.Split(' ', 3).ElementAtOrDefault(1);
            if (status is null or "Complete" or "Cancelled") return null;
            return new UpdateFailureReport(log.TrimEnd(), status != "Failed");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private void Write(string status, string detail)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            File.AppendAllText(LogPath,
                $"{DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)} {status} {detail}{Environment.NewLine}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Diagnostics must never stop an update or mask its original failure.
        }
    }

    private static string SafeVersion(string text) => Version.TryParse(text, out var version) ? version.ToString() : "unknown";
}

internal sealed class SelfUpdateException(UpdateFailureReport report, Exception inner)
    : Exception("The BoxMate self-update failed.", inner)
{
    internal UpdateFailureReport Report { get; } = report;
}

internal sealed record UpdateFailureReport(string Log, bool Interrupted)
{
    internal string ForDiscord()
    {
        var header = Interrupted ? "BoxMate self-update did not finish." : "BoxMate self-update failed.";
        // Discord's standard message limit is 2,000 characters; keep the most recent stage.
        var excerpt = Log.Length <= 1700 ? Log : "[Earlier steps omitted]\n" + Log[^1650..];
        return header + "\n\n```text\n" + excerpt.Replace("```", "'''", StringComparison.Ordinal) + "\n```";
    }
}
