using System.Text.RegularExpressions;
using LagLens.Core.Models;

namespace LagLens.Core.Storage;

public interface IIncidentRepository : IDisposable
{
    void Initialize();
    Task SaveIncidentAsync(IncidentRecord incident, CancellationToken ct = default);
    Task<IReadOnlyList<IncidentRecord>> GetIncidentsAsync(
        DateTime? fromUtc = null,
        DateTime? toUtc = null,
        IncidentSeverity? minSeverity = null,
        IncidentType? type = null,
        string? processFilter = null,
        int limit = 200,
        CancellationToken ct = default);
    Task<IncidentRecord?> GetIncidentByIdAsync(string id, CancellationToken ct = default);
    Task DeleteIncidentAsync(string id, CancellationToken ct = default);

    Task RecordDailyRollupAsync(DailyStatsRecord rollup, int newIncidents = 0, string? topBottleneck = null, CancellationToken ct = default);
    Task<IReadOnlyList<DailyStatsRecord>> GetDailyStatsAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);

    Task SaveBookmarkAsync(BookmarkRecord bookmark, CancellationToken ct = default);
    Task<IReadOnlyList<BookmarkRecord>> GetBookmarksAsync(int limit = 200, CancellationToken ct = default);
    Task DeleteBookmarkAsync(string id, CancellationToken ct = default);

    Task SaveGamingSessionAsync(GamingSessionRecord session, CancellationToken ct = default);
    Task<IReadOnlyList<GamingSessionRecord>> GetGamingSessionsAsync(int limit = 100, CancellationToken ct = default);

    Task SaveComparisonSessionAsync(ComparisonSession session, CancellationToken ct = default);
    Task<IReadOnlyList<ComparisonSession>> GetComparisonSessionsAsync(int limit = 50, CancellationToken ct = default);
    Task DeleteComparisonSessionAsync(string id, CancellationToken ct = default);

    Task EnforceRetentionAsync(int retentionDays, CancellationToken ct = default);
    Task ClearAllHistoryAsync(CancellationToken ct = default);
}

public interface ISettingsService
{
    AppSettings Current { get; }
    AppSettings Load();
    void Save(AppSettings settings);
    AppSettings ResetToDefaults();
}

/// <summary>
/// Redacts usernames, local file paths, and machine identifiers for share cards and exports.
/// </summary>
public static partial class PrivacyRedactor
{
    [GeneratedRegex(@"[A-Za-z]:\\Users\\[^\\/\s""']+", RegexOptions.IgnoreCase)]
    private static partial Regex UserPathRegex();

    public static string RedactText(string? input, bool enabled = true)
    {
        if (string.IsNullOrEmpty(input) || !enabled)
        {
            return input ?? string.Empty;
        }

        string userName = Environment.UserName;
        string machineName = Environment.MachineName;

        string output = UserPathRegex().Replace(input, @"C:\Users\[redacted]");

        if (!string.IsNullOrWhiteSpace(userName) && userName.Length >= 2)
        {
            output = Regex.Replace(output, Regex.Escape(userName), "[user]", RegexOptions.IgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(machineName) && machineName.Length >= 3)
        {
            output = Regex.Replace(output, Regex.Escape(machineName), "[pc]", RegexOptions.IgnoreCase);
        }

        return output;
    }

    public static string RedactProcessName(string? name, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Unknown";
        if (!enabled) return name;
        return RedactText(name, true);
    }
}
