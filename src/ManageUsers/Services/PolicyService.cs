using ManageUsers.Models;
using System.Text.RegularExpressions;

namespace ManageUsers.Services;

/// <summary>
/// Calculates the deletion policy from area/room inventory data using Config.yaml rules.
/// Rules are evaluated in order — first match wins.
/// </summary>
public sealed class PolicyService
{
    private readonly LogService _log;
    private readonly PolicyConfig _config;

    public PolicyService(LogService log, PolicyConfig config)
    {
        _log = log;
        _config = config;
    }

    /// <summary>
    /// Determine the deletion policy based on area, room, and whether it's end of term.
    /// </summary>
    public DeletionPolicy Calculate(InventoryData inventory, bool isEndOfTerm, bool forceMode)
    {
        // Config.yaml or Sessions.yaml exists but could not be used, so the accounts it
        // protects are unknown. Nothing is deleted, and --force does not override that.
        if (_config.Unusable)
        {
            _log.Error("Config.yaml or Sessions.yaml could not be used — deleting nothing this run");
            return new DeletionPolicy
            {
                DurationDays = -1,
                Strategy = DeletionStrategy.LoginAndCreation,
                ForceTermDeletion = false
            };
        }

        if (forceMode)
        {
            _log.Info("Force mode — duration set to 0 days");
            return new DeletionPolicy
            {
                DurationDays = 0,
                Strategy = DeletionStrategy.LoginAndCreation,
                ForceTermDeletion = false
            };
        }

        var catalog = inventory.Catalog.Trim();
        var area = inventory.Area.Trim();
        var room = inventory.Location.Trim();
        var usage = inventory.Usage.Trim();

        // Evaluate rules in order — first match wins
        foreach (var rule in _config.Policies)
        {
            if (Matches(rule.Match, catalog, area, room, usage))
            {
                if (isEndOfTerm && rule.ForceAtEndOfTerm)
                {
                    _log.Info($"Rule '{rule.Name}' matched + end of term → force delete");
                    return new DeletionPolicy
                    {
                        DurationDays = 0,
                        Strategy = DeletionStrategy.LoginAndCreation,
                        ForceTermDeletion = true
                    };
                }

                _log.Info($"Rule '{rule.Name}' matched → {rule.DurationDays} days, {rule.Strategy}");
                return new DeletionPolicy
                {
                    DurationDays = rule.DurationDays,
                    Strategy = ParseStrategy(rule.Strategy),
                    ForceTermDeletion = false
                };
            }
        }

        // No rule matched — use default
        var def = _config.DefaultPolicy;
        _log.Info($"No rule matched catalog='{catalog}'/area='{area}'/room='{room}'/usage='{usage}' → default policy: {def.DurationDays} days, {def.Strategy}");
        return new DeletionPolicy
        {
            DurationDays = def.DurationDays,
            Strategy = ParseStrategy(def.Strategy),
            ForceTermDeletion = false
        };
    }

    private static bool Matches(MatchCriteria match, string catalog, string area, string room, string usage)
    {
        bool catalogMatch = string.IsNullOrWhiteSpace(match.Catalog)
            || Regex.IsMatch(catalog, match.Catalog, RegexOptions.IgnoreCase);
        bool areaMatch = string.IsNullOrWhiteSpace(match.Area)
            || Regex.IsMatch(area, match.Area, RegexOptions.IgnoreCase);
        bool roomMatch = string.IsNullOrWhiteSpace(match.Room)
            || Regex.IsMatch(room, match.Room, RegexOptions.IgnoreCase);
        bool usageMatch = string.IsNullOrWhiteSpace(match.Usage)
            || Regex.IsMatch(usage, match.Usage, RegexOptions.IgnoreCase);

        // Collect only the criteria that are actually specified
        var specified = new List<bool>();
        if (!string.IsNullOrWhiteSpace(match.Catalog)) specified.Add(catalogMatch);
        if (!string.IsNullOrWhiteSpace(match.Area)) specified.Add(areaMatch);
        if (!string.IsNullOrWhiteSpace(match.Room)) specified.Add(roomMatch);
        if (!string.IsNullOrWhiteSpace(match.Usage)) specified.Add(usageMatch);

        // If nothing specified, no match
        if (specified.Count == 0) return false;

        // All specified criteria must match (AND logic)
        return specified.All(m => m);
    }

    private static DeletionStrategy ParseStrategy(string strategy) =>
        strategy?.ToLowerInvariant() switch
        {
            "creation_only" => DeletionStrategy.CreationOnly,
            _ => DeletionStrategy.LoginAndCreation
        };

    /// <summary>
    /// Check if current date is at or past an end-of-term boundary based on Config.yaml dates.
    /// </summary>
    public bool IsEndOfTerm() => IsEndOfTerm(DateTime.Now);

    public bool IsEndOfTerm(DateTime date)
    {
        if (_config.EndOfTermDates.Count == 0)
            return false;

        foreach (var term in _config.EndOfTermDates)
        {
            if (date.Month == term.Month && date.Day >= term.Day)
                return true;
        }

        return false;
    }
}
