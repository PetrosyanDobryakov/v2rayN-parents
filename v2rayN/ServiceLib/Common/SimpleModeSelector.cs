namespace ServiceLib.Common;

public sealed record SimpleServerSnapshot(string IndexId, string Remarks, string Host, int DelayMillis);

/// <summary>
/// Deterministic rules for the simple mode: region detection, Russia exclusion,
/// best-server picking. No UI or storage access; covered by unit tests.
/// Port of the Android SimpleModeSelector.
/// </summary>
public static class SimpleModeSelector
{
    public const string RegionAuto = "AUTO";
    public const string RegionOther = "OTHER";
    public const string RegionLV = "LV";
    public const string RegionLT = "LT";
    public const string RegionEE = "EE";
    public const string RegionFI = "FI";
    public const string RegionSE = "SE";
    public const string RegionDE = "DE";
    public const string RegionNL = "NL";
    public const string RegionPL = "PL";
    public const string RegionRU = "RU";

    public static readonly List<string> RegionOrder =
    [
        RegionAuto,
        RegionLV, RegionLT, RegionEE, RegionFI,
        RegionSE, RegionDE, RegionNL, RegionPL,
        RegionRU, RegionOther,
    ];

    private static readonly Dictionary<string, int> AutoPriority = new()
    {
        [RegionLV] = 0,
        [RegionLT] = 1,
        [RegionEE] = 2,
        [RegionFI] = 3,
        [RegionSE] = 4,
        [RegionDE] = 5,
        [RegionNL] = 6,
        [RegionPL] = 7,
        [RegionOther] = 8,
        [RegionRU] = 1000,
    };

    public static int PriorityOf(string region) =>
        AutoPriority.TryGetValue(region, out var p) ? p : 9;

    /// <summary>Conservative RU detection: remark or host clearly pointing at Russia.</summary>
    public static bool IsRussian(string remarks, string host = "")
    {
        var r = (remarks ?? "").ToLowerInvariant();
        var h = (host ?? "").ToLowerInvariant();
        if (h == "ru" || h.EndsWith(".ru") || h.EndsWith(".su"))
        {
            return true;
        }
        var markers = new[]
        {
            "russia", "russian", "росси", "москв", "moscow", "msk",
            "петербург", "piter", "spb", "kazan", "казань",
            "novosibirsk", "ekaterinburg", "ekb", "samara", "krasnodar",
            "\uD83C\uDDF7\uD83C\uDDFA",
        };
        if (markers.Any(m => r.Contains(m) || (m.Length > 3 && h.Contains(m))))
        {
            return true;
        }
        var shortRu = new[] { "-ru-", "-ru ", " ru ", "(ru)", "[ru]", "|ru|", "_ru_", ".ru-" };
        return shortRu.Any(m => r.Contains(m));
    }

    /// <summary>Best-effort region guess from remark/host. Never throws.</summary>
    public static string DetectRegion(string remarks, string host = "")
    {
        if (IsRussian(remarks, host))
        {
            return RegionRU;
        }
        var text = $"{remarks} {host}".ToLowerInvariant();
        bool Has(params string[] keys) => keys.Any(text.Contains);
        return text switch
        {
            _ when Has("latvia", "латви", "riga", "\uD83C\uDDF1\uD83C\uDDFB") => RegionLV,
            _ when Has("lithuania", "литв", "vilnius", "\uD83C\uDDF1\uD83C\uDDF9") => RegionLT,
            _ when Has("estonia", "эстони", "tallinn", "\uD83C\uDDEA\uD83C\uDDEA") => RegionEE,
            _ when Has("finland", "финлянд", "helsinki", "\uD83C\uDDEB\uD83C\uDDEE") => RegionFI,
            _ when Has("sweden", "швеци", "stockholm", "\uD83C\uDDF8\uD83C\uDDEA") => RegionSE,
            _ when Has("germany", "германи", "frankfurt", "berlin", "falkenstein", "nuremberg", "\uD83C\uDDE9\uD83C\uDDEA") => RegionDE,
            _ when Has("netherlands", "нидерланд", "amsterdam", "rotterdam", "\uD83C\uDDF3\uD83C\uDDF1") => RegionNL,
            _ when Has("poland", "польш", "warsaw", "\uD83C\uDDF5\uD83C\uDDF1") => RegionPL,
            _ => RegionOther,
        };
    }

    /// <summary>Filters snapshots by region. AUTO excludes Russia.</summary>
    public static List<SimpleServerSnapshot> FilterByRegion(List<SimpleServerSnapshot> servers, string region)
    {
        var normalized = (region ?? RegionAuto).ToUpperInvariant();
        if (normalized == RegionAuto || !RegionOrder.Contains(normalized))
        {
            return servers.Where(s => DetectRegion(s.Remarks, s.Host) != RegionRU).ToList();
        }
        return servers.Where(s => DetectRegion(s.Remarks, s.Host) == normalized).ToList();
    }

    /// <summary>Picks the best server: known positive delay, ordered by (AUTO priority, delay).</summary>
    public static SimpleServerSnapshot? PickBest(List<SimpleServerSnapshot> servers, string region, int maxDelayMillis = 5000)
    {
        var usable = FilterByRegion(servers, region).Where(s => s.DelayMillis > 0 && s.DelayMillis <= maxDelayMillis).ToList();
        if (usable.Count == 0)
        {
            return null;
        }
        var normalized = (region ?? RegionAuto).ToUpperInvariant();
        if (normalized == RegionAuto || !RegionOrder.Contains(normalized))
        {
            return usable
                .OrderBy(s => PriorityOf(DetectRegion(s.Remarks, s.Host)))
                .ThenBy(s => s.DelayMillis)
                .First();
        }
        return usable.MinBy(s => s.DelayMillis);
    }

    /// <summary>Best N servers for the fast path: region-filtered, known positive delay.</summary>
    public static List<SimpleServerSnapshot> TopN(List<SimpleServerSnapshot> servers, string region, int n)
    {
        if (n <= 0)
        {
            return [];
        }
        var usable = FilterByRegion(servers, region).Where(s => s.DelayMillis > 0).ToList();
        var normalized = (region ?? RegionAuto).ToUpperInvariant();
        var ordered = (normalized == RegionAuto || !RegionOrder.Contains(normalized))
            ? usable
                .OrderBy(s => PriorityOf(DetectRegion(s.Remarks, s.Host)))
                .ThenBy(s => s.DelayMillis)
                .ToList()
            : usable.OrderBy(s => s.DelayMillis).ToList();
        return ordered.Take(n).ToList();
    }

    public enum Quality { None, Excellent, Good, Medium, Poor }

    public static Quality QualityFor(int delayMillis, bool isRunning)
    {
        if (!isRunning || delayMillis <= 0)
        {
            return Quality.None;
        }
        return delayMillis switch
        {
            < 300 => Quality.Excellent,
            < 700 => Quality.Good,
            < 1500 => Quality.Medium,
            _ => Quality.Poor,
        };
    }
}
