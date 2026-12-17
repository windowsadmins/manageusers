

using ManageUsers.Models;

namespace ManageUsers.Services;

/// <summary>
/// Main orchestrator — runs the full ManageUsers workflow.
/// </summary>
public sealed class ManageUsersEngine
{
    private readonly LogService _log;
    private readonly ConfigService _config;
    private readonly PolicyConfig _policyConfig;
    private readonly PolicyService _policy;
    private readonly UserEnumerationService _enum;
    private readonly UserDeletionService _delete;
    private readonly RepairService _repair;
    private readonly RecycleBinService _recycleBin;
    private readonly PerUserTaskService _perUserTasks;
    private readonly bool _simulate;
    private readonly bool _force;
    private readonly IReadOnlyCollection<string>? _only;

    /// <summary>The reason behind the most recent delete decision, carried into the plan.</summary>
    private string _lastReason = "";

    /// <param name="only">
    /// When set, a live run removes nothing outside these account names and profile folder
    /// names: the list a person confirmed after a simulation.
    /// </param>
    public ManageUsersEngine(bool simulate, bool force, string? inventoryPath = null, IReadOnlyCollection<string>? only = null)
    {
        _only = only is { Count: > 0 } ? only : null;
        _simulate = simulate;
        _force = force;
        _log = new LogService();
        _config = new ConfigService(_log, inventoryPath);
        _policyConfig = _config.LoadPolicyConfig();
        _policy = new PolicyService(_log, _policyConfig);
        _enum = new UserEnumerationService(_log);
        _delete = new UserDeletionService(_log, _config, simulate, _only);
        _repair = new RepairService(_log, simulate);
        _recycleBin = new RecycleBinService(_log, simulate);
        _perUserTasks = new PerUserTaskService(_log, simulate);
    }

    public int Run()
    {
        _log.Info("========================================");
        _log.Info("ManageUsers starting");
        _log.Info($"Mode: {(_simulate ? "SIMULATE" : "LIVE")} | Force: {_force}");
        if (_only != null)
            _log.Info($"Limited to {_only.Count} confirmed item(s): {string.Join(", ", _only)}");
        _log.Info("========================================");

        try
        {
            // Load configuration
            var sessions = _config.LoadSessions();
            if (sessions.Unusable)
                _policyConfig.Unusable = true;
            var inventory = _config.LoadInventory();
            var exclusions = _config.GetEffectiveExclusions(sessions, _policyConfig.Exclusions);
            var protectedSids = _config.GetProtectedSids(_policyConfig.ProtectedSids);
            var protectAdmins = !_policyConfig.DeleteAdmins;

            // Specific admin accounts an operator has opted in to deleting while the
            // global admin guard is still on. Exclusions always win over this list.
            var deletableAdmins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in _policyConfig.DeletableAdmins ?? [])
            {
                if (!string.IsNullOrWhiteSpace(a) && !exclusions.Contains(a.Trim()))
                    deletableAdmins.Add(a.Trim());
            }

            _log.Info($"Exclusions loaded: {exclusions.Count} users");
            _log.Info($"Protected SIDs loaded: {protectedSids.Count}");
            _log.Info($"Administrator protection: {(protectAdmins ? "ENABLED — local admins are never deleted (delete_admins: false)" : "DISABLED — admins are eligible for deletion (delete_admins: true)")}");
            if (protectAdmins && deletableAdmins.Count > 0)
                _log.Info($"Admins explicitly opted in to deletion (deletable_admins): {string.Join(", ", deletableAdmins)}");
            _log.Info($"Inventory: area={inventory.Area}, location={inventory.Location}, usage={inventory.Usage}");

            // Process deferred deletions from previous runs
            if (_policyConfig.Unusable)
                _log.Warning("Config.yaml or Sessions.yaml could not be used — leaving deferred deletions for a later run");
            else
                _delete.ProcessDeferredDeletions(sessions, exclusions, protectedSids);

            // Gather user session data
            var users = _enum.GetUserSessions(exclusions, protectedSids, protectAdmins, deletableAdmins);
            _log.Info($"Found {users.Count} non-excluded user(s) to evaluate");

            // Repair user states
            _repair.RepairUserStates(users);

            // Calculate deletion policy
            var isEndOfTerm = _policy.IsEndOfTerm();
            var policy = _policy.Calculate(inventory, isEndOfTerm, _force);
            _log.Info($"Deletion policy: {policy}");
            _log.Info($"End of term: {isEndOfTerm}");

            _log.Audit("RUN_START", $"mode={(_simulate ? "simulate" : "live")} force={_force} usage={inventory.Usage} policy={policy} endOfTerm={isEndOfTerm}");

            // Main deletion loop
            var deletedCount = 0;
            var now = DateTime.Now;

            foreach (var user in WithProfile(users))
            {
                var shouldDelete = EvaluateUser(user, policy, now);

                if (shouldDelete)
                {
                    if (_delete.DeleteUser(user.Username, sessions, _lastReason))
                        deletedCount++;
                }
            }

            // Clean up orphaned users -- local accounts with no profile directory.
            //
            // These go through EvaluateUser like every other account. They used to be
            // deleted here unconditionally, which meant a device set to duration_days:
            // -1 still lost accounts, and a shared-lab account created that afternoon
            // was reaped at 03:00 before anyone could log in and give it a profile.
            var orphanCandidates = _enum.FindOrphanedUsers(exclusions, protectedSids, protectAdmins, deletableAdmins);
            if (orphanCandidates.Count > 0)
            {
                _log.Info($"Found {orphanCandidates.Count} orphan candidate(s) with no profile");

                var orphans = new List<(string Name, string Reason)>();
                foreach (var candidate in orphanCandidates)
                {
                    if (EvaluateUser(candidate, policy, now))
                        orphans.Add((candidate.Username, _lastReason));
                }

                if (orphans.Count > 0)
                {
                    deletedCount += _delete.RemoveOrphanedUsers(orphans, sessions);
                }
                else
                {
                    _log.Info("No orphan candidate is past the retention policy -- keeping all");
                }
            }

            // Clean up stale Entra/cached profiles (no local account)
            var staleProfiles = _enum.GetStaleProfiles(exclusions, protectedSids);
            if (staleProfiles.Count > 0)
            {
                _log.Info($"Found {staleProfiles.Count} stale profile(s) with no local account");
                foreach (var profile in staleProfiles)
                {
                    if (EvaluateStaleProfile(profile, policy, now))
                    {
                        if (_delete.RemoveStaleProfile(profile, _lastReason))
                            deletedCount++;
                    }
                }
            }

            // Remediate corrupt profile state left by partial deletions (dangling
            // ProfileList entries, folders missing NTUSER.DAT). These break the next
            // logon for that SID, so they bypass retention policy. Runs after the
            // stale-profile pass so freshly removed profiles aren't re-evaluated.
            var corruptProfiles = _policyConfig.Unusable
                ? []
                : _enum.GetCorruptProfiles(exclusions, protectedSids);
            if (_policyConfig.Unusable)
                _log.Warning("Config.yaml or Sessions.yaml could not be used — skipping corrupt-profile remediation this run");
            if (corruptProfiles.Count > 0)
            {
                _log.Info($"Found {corruptProfiles.Count} corrupt profile(s) to remediate");
                foreach (var profile in corruptProfiles)
                {
                    if (_delete.RemoveStaleProfile(profile, "corrupt profile state left by a partial deletion"))
                        deletedCount++;
                }
            }

            // Reclaim recycle bins whose SID no longer has a profile. Removing a
            // profile did not used to remove its recycle bin, so every machine
            // carries the deleted files of every user reaped before this shipped —
            // unattributable once the profile and its ProfileList entry are gone.
            // Runs last so bins emptied by this run's deletions are already handled.
            _recycleBin.SweepOrphaned();

            // Same leftover class, different store: tasks a deleted profile left behind.
            // These are what wedge the Task Scheduler once enough of them pile up.
            _perUserTasks.SweepOrphaned();

            // Update hidden users on login screen
            _repair.UpdateHiddenUsers(exclusions, _enum.GetLocalAccountNames());

            if (_simulate)
                PlanWriter.Write(_log, _delete.Planned);

            var removed = _delete.RemovedItems;
            _log.Audit("RUN_SUMMARY", $"mode={(_simulate ? "simulate" : "live")} removed={removed.Count} items=[{string.Join(", ", removed)}]");

            _log.Info("========================================");
            _log.Info(RunWording.Summary(_simulate, deletedCount));
            _log.Info("========================================");
            return 0;
        }
        catch (Exception ex)
        {
            _log.Error($"Fatal error: {ex.Message}");
            _log.Error(ex.StackTrace ?? "");
            return 1;
        }
        finally
        {
            _log.Dispose();
        }
    }

    /// <summary>
    /// The accounts the main pass evaluates. An account with no profile is left to the
    /// orphan pass, which dates it by its password age; the main pass has no profile folder
    /// to date it by, and evaluating it in both listed it twice in a simulation.
    /// </summary>
    internal static IEnumerable<UserSessionInfo> WithProfile(IEnumerable<UserSessionInfo> users) =>
        users.Where(u => u.HasProfile);

    /// <summary>Audits a delete decision and remembers its reason for the simulation plan.</summary>
    private void Decide(string kind, string name, string reason)
    {
        _lastReason = reason;
        _log.Audit("DELETE_DECISION", $"{kind}={name} reason={reason}");
    }

    private bool EvaluateUser(UserSessionInfo user, DeletionPolicy policy, DateTime now)
    {
        // Force term deletion — delete everything
        if (policy.ForceTermDeletion)
        {
            Decide("user", user.Username, $"end-of-term force deletion");
            return true;
        }

        // duration_days: -1 means never delete
        if (policy.DurationDays < 0)
        {
            _log.Info($"Never-delete policy: {user.Username} — keep");
            return false;
        }

        var threshold = TimeSpan.FromDays(policy.DurationDays);

        switch (policy.Strategy)
        {
            case DeletionStrategy.CreationOnly:
            {
                var age = now - user.CreationDate;
                if (age >= threshold)
                {
                    Decide("user", user.Username, $"created {age.Days}d ago (threshold {policy.DurationDays}d, CreationOnly)");
                    return true;
                }
                _log.Info($"CreationOnly: {user.Username} created {age.Days}d ago (threshold {policy.DurationDays}d) — keep");
                return false;
            }

            case DeletionStrategy.LoginAndCreation:
            {
                var creationAge = now - user.CreationDate;
                var loginAge = user.LastLogin.HasValue ? now - user.LastLogin.Value : TimeSpan.MaxValue;

                if (creationAge >= threshold && loginAge >= threshold)
                {
                    Decide("user", user.Username, $"created {creationAge.Days}d ago, last login {(user.LastLogin.HasValue ? $"{loginAge.Days}d ago" : "never")} (threshold {policy.DurationDays}d, LoginAndCreation)");
                    return true;
                }
                _log.Info($"LoginAndCreation: {user.Username} created {creationAge.Days}d ago, last login {(user.LastLogin.HasValue ? $"{loginAge.Days}d ago" : "never")} (threshold {policy.DurationDays}d) — keep");
                return false;
            }

            default:
                return false;
        }
    }

    private bool EvaluateStaleProfile(StaleProfileInfo profile, DeletionPolicy policy, DateTime now)
    {
        if (policy.ForceTermDeletion)
        {
            Decide("profile", profile.FolderName, $"end-of-term force deletion (stale profile)");
            return true;
        }

        if (policy.DurationDays < 0)
        {
            _log.Info($"Never-delete policy: stale profile {profile.FolderName} — keep");
            return false;
        }

        var threshold = TimeSpan.FromDays(policy.DurationDays);

        switch (policy.Strategy)
        {
            case DeletionStrategy.CreationOnly:
            {
                var age = now - profile.CreationDate;
                if (age >= threshold)
                {
                    Decide("profile", profile.FolderName, $"stale profile created {age.Days}d ago (threshold {policy.DurationDays}d, CreationOnly)");
                    return true;
                }
                _log.Info($"CreationOnly: stale profile {profile.FolderName} created {age.Days}d ago (threshold {policy.DurationDays}d) — keep");
                return false;
            }

            case DeletionStrategy.LoginAndCreation:
            {
                var creationAge = now - profile.CreationDate;
                var lastUseAge = profile.LastUseTime.HasValue ? now - profile.LastUseTime.Value : TimeSpan.MaxValue;

                if (creationAge >= threshold && lastUseAge >= threshold)
                {
                    Decide("profile", profile.FolderName, $"stale profile created {creationAge.Days}d ago, last use {(profile.LastUseTime.HasValue ? $"{lastUseAge.Days}d ago" : "never")} (threshold {policy.DurationDays}d, LoginAndCreation)");
                    return true;
                }
                _log.Info($"LoginAndCreation: stale profile {profile.FolderName} created {creationAge.Days}d ago, last use {(profile.LastUseTime.HasValue ? $"{lastUseAge.Days}d ago" : "never")} (threshold {policy.DurationDays}d) — keep");
                return false;
            }

            default:
                return false;
        }
    }
}
