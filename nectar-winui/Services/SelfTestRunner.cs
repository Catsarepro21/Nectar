using System.Text;
using System.Text.Json;

namespace Nectar.WinUI.Services;

public enum SelfTestStatus
{
    Pass = 0,
    Warning = 1,
    Fail = 2,
    Unavailable = 3,
    Disabled = 4,
    RequiresHardware = 5,
    NotTested = 6
}

public sealed record SelfTestCheckResult(
    string Id,
    string Category,
    string Name,
    SelfTestStatus Status,
    string Summary,
    string? Detail = null,
    string? Remediation = null);

public sealed record SelfTestReport(
    DateTimeOffset RunAtUtc,
    string Mode,
    string OsDescription,
    string Architecture,
    double DisplayRefreshHz,
    double FrameBudgetMs,
    bool ReducedMotionEnabled,
    double WorkingSetMb,
    double PrivateMemoryMb,
    double ManagedHeapMb,
    int ThreadCount,
    int HandleCount,
    int PassCount,
    int WarningCount,
    int FailCount,
    int UnavailableCount,
    List<SelfTestCheckResult> Checks,
    int DisabledCount = 0,
    int RequiresHardwareCount = 0,
    int NotTestedCount = 0,
    string AppVersion = "");

/// <summary>
/// Platform-neutral self-test report builder and strict redaction helper shared by
/// DiagnosticsService and xUnit tests. Guarantees zero credentials, tokens, private
/// message contents, clipboard text, user paths, or exact GPS coordinates appear in
/// exported reports.
/// </summary>
public static class SelfTestReportBuilder
{
    public static SelfTestReport Build(
        string mode,
        string osDescription,
        string architecture,
        double displayRefreshHz,
        double frameBudgetMs,
        bool reducedMotionEnabled,
        double workingSetMb,
        double privateMemoryMb,
        double managedHeapMb,
        int threadCount,
        int handleCount,
        IEnumerable<SelfTestCheckResult> checks,
        string appVersion = "")
    {
        var sanitizedChecks = checks.Select(c => c with
        {
            Summary = ReliabilityHelpers.RedactDiagnosticsText(c.Summary),
            Detail = c.Detail is null ? null : ReliabilityHelpers.RedactDiagnosticsText(c.Detail),
            Remediation = c.Remediation is null ? null : ReliabilityHelpers.RedactDiagnosticsText(c.Remediation)
        }).ToList();

        return new SelfTestReport(
            RunAtUtc: DateTimeOffset.UtcNow,
            Mode: mode,
            OsDescription: osDescription,
            Architecture: architecture,
            DisplayRefreshHz: Math.Round(displayRefreshHz, 2),
            FrameBudgetMs: Math.Round(frameBudgetMs, 2),
            ReducedMotionEnabled: reducedMotionEnabled,
            WorkingSetMb: Math.Round(workingSetMb, 1),
            PrivateMemoryMb: Math.Round(privateMemoryMb, 1),
            ManagedHeapMb: Math.Round(managedHeapMb, 1),
            ThreadCount: threadCount,
            HandleCount: handleCount,
            PassCount: sanitizedChecks.Count(c => c.Status == SelfTestStatus.Pass),
            WarningCount: sanitizedChecks.Count(c => c.Status == SelfTestStatus.Warning),
            FailCount: sanitizedChecks.Count(c => c.Status == SelfTestStatus.Fail),
            UnavailableCount: sanitizedChecks.Count(c => c.Status == SelfTestStatus.Unavailable),
            Checks: sanitizedChecks,
            DisabledCount: sanitizedChecks.Count(c => c.Status == SelfTestStatus.Disabled),
            RequiresHardwareCount: sanitizedChecks.Count(c => c.Status == SelfTestStatus.RequiresHardware),
            NotTestedCount: sanitizedChecks.Count(c => c.Status == SelfTestStatus.NotTested),
            AppVersion: appVersion);
    }

    public static string SerializeSanitizedJson(SelfTestReport report)
    {
        string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        return ReliabilityHelpers.RedactDiagnosticsText(json);
    }

    public static string FormatHumanSummary(SelfTestReport report) =>
        $"{report.Mode} Self-Test: {report.PassCount} pass, {report.WarningCount} warn, {report.FailCount} fail, " +
        $"{report.RequiresHardwareCount} req-hw, {report.DisabledCount} disabled, {report.UnavailableCount} unavail, {report.NotTestedCount} not-tested | " +
        $"{report.DisplayRefreshHz:F0} Hz ({report.FrameBudgetMs:F2} ms) | WS {report.WorkingSetMb:F1} MB | Handles {report.HandleCount}";

    public static string FormatClipboardSummary(SelfTestReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Nectar {report.AppVersion} — {report.Mode} Self-Test ({report.RunAtUtc:yyyy-MM-dd HH:mm:ss} UTC)");
        sb.AppendLine($"Env: {report.OsDescription} ({report.Architecture}) | Display: {report.DisplayRefreshHz:F0} Hz ({report.FrameBudgetMs:F2} ms) | ReducedMotion: {report.ReducedMotionEnabled}");
        sb.AppendLine($"Resources: WS {report.WorkingSetMb:F1} MB, Private {report.PrivateMemoryMb:F1} MB, Heap {report.ManagedHeapMb:F1} MB, Threads {report.ThreadCount}, Handles {report.HandleCount}");
        sb.AppendLine($"Totals: {report.PassCount} PASS, {report.WarningCount} WARN, {report.FailCount} FAIL, {report.RequiresHardwareCount} REQUIRES_HARDWARE, {report.DisabledCount} DISABLED, {report.UnavailableCount} UNAVAILABLE, {report.NotTestedCount} NOT_TESTED");
        foreach (var c in report.Checks)
        {
            sb.AppendLine($"- [{c.Status.ToString().ToUpperInvariant()}] {c.Name}: {c.Summary}");
            if (!string.IsNullOrWhiteSpace(c.Remediation))
            {
                sb.AppendLine($"    Remediation: {c.Remediation}");
            }
        }
        return ReliabilityHelpers.RedactDiagnosticsText(sb.ToString());
    }
}
