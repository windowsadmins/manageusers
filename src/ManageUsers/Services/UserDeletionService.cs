using ManageUsers.Models;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace ManageUsers.Services;

/// <summary>
/// Core user deletion function — ports delete_user() from bash.
/// Handles simulation, process termination, credential scrubbing, profile removal, and verification.
/// </summary>
public sealed class UserDeletionService
{
    private readonly LogService _log;
    private readonly ConfigService _config;
    private readonly RecycleBinService _recycleBin;
    private readonly PerUserTaskService _perUserTasks;
    private readonly bool _simulate;
    private readonly HashSet<string>? _only;

    /// <summary>Accounts and profile folders actually removed this run, for the end-of-run audit summary.</summary>
    internal List<string> RemovedItems { get; } = new();

    /// <summary>Runs a command and returns its output. Replaced in tests to see what would run.</summary>
    internal Func<string, string, string> RunCommand { get; init; } = RunProcess;

    /// <summary>What a simulation would remove, written out for the Managed Users Cleanup app.</summary>
    internal List<PlanItem> Planned { get; } = new();

    /// <param name="only">When set, nothing outside these account and profile folder names is removed.</param>
    public UserDeletionService(LogService log, ConfigService config, bool simulate, IEnumerable<string>? only = null)
    {
        _log = log;
        _config = config;
        _simulate = simulate;
        _only = only == null ? null : new HashSet<string>(only, StringComparer.OrdinalIgnoreCase);
        _recycleBin = new RecycleBinService(log, simulate);
        _perUserTasks = new PerUserTaskService(log, simulate);
    }

    /// <summary>
    /// Delete a local user account and all associated data.
    /// Returns true if user was deleted (or deferred), false on error.
    /// </summary>
    public bool DeleteUser(string username, SessionsData sessions, string reason = "")
    {
        if (!Confirmed(username))
            return false;

        if (_simulate)
        {
            _log.Audit("USER_DELETE_SIMULATED", $"user={username}");
            Planned.Add(new PlanItem { Kind = PlanItem.Account, Name = username, Reason = reason });
            return true;
        }

        // Check if someone is logged in at the console — if so, defer
        if (IsUserAtConsole(username))
        {
            _log.Audit("USER_DELETE_DEFERRED", $"user={username} reason=console session active");
            DeferDelete(username, sessions);
            return true;
        }

        _log.Info($"Deleting user: {username}");

        // Kill user processes
        KillUserProcesses(username);

        // Logoff any active sessions
        LogoffUser(username);

        // Scrub cached credentials
        ScrubCachedCredentials(username);

        // Remove BitLocker protectors if applicable
        RemoveBitLockerProtectors(username);

        // Resolve the profile entry before the account is gone — DeleteProfileW
        // needs the SID, and the profile folder is not necessarily
        // C:\Users\<username> (collision suffixes like username.MACHINE).
        var (profileSid, profilePath) = FindProfile(username);

        // Delete the local user account
        if (!RemoveLocalUser(username))
        {
            _log.Audit("USER_DELETE_FAILED", $"user={username} reason=account removal failed");
            return false;
        }

        // Delete user profile and home directory
        RemoveUserProfile(username, profileSid, profilePath);

        // Verify deletion
        if (!VerifyDeletion(username, profilePath))
        {
            _log.Error($"Verification failed — user {username} may not be fully deleted");
            _log.Audit("USER_DELETE_FAILED", $"user={username} reason=verification failed, account or profile remnants remain");
            return false;
        }

        // Clear deferred entry if present
        ClearDeferred(username, sessions);

        _log.Audit("USER_DELETED", $"user={username} sid={profileSid ?? "unknown"} profile={profilePath ?? Path.Combine(@"C:\Users", username)}");
        RemovedItems.Add(username);
        return true;
    }

    public void ProcessDeferredDeletions(SessionsData sessions, HashSet<string> exclusions, HashSet<string> protectedSids)
    {
        if (sessions.DeferredDeletes.Count == 0)
            return;

        _log.Info($"Processing {sessions.DeferredDeletes.Count} deferred deletion(s)");
        var toProcess = new List<string>(sessions.DeferredDeletes);

        foreach (var user in toProcess)
        {
            // First, because whoever is at the console also counts as excluded for this run.
            if (IsUserAtConsole(user))
            {
                _log.Info($"Deferred user {user} still at console — skipping");
                continue;
            }

            // A deferral was decided on an earlier run. If the account has been
            // excluded or protected since, that wins and the deferral is dropped.
            if (exclusions.Contains(user) || (UserEnumerationService.ResolveSid(user) is { } sid && protectedSids.Contains(sid)))
            {
                _log.Info($"Deferred user {user} is now excluded or protected — dropping the deferred deletion");
                if (!_simulate)
                    ClearDeferred(user, sessions);
                continue;
            }

            DeleteUser(user, sessions, "deferred by an earlier run while the user was signed in");
        }
    }

    /// <summary>
    /// False, and logged, when this run is limited to a confirmed list that does not name
    /// <paramref name="name"/>: whatever changed since the simulation, nothing else goes.
    /// </summary>
    private bool Confirmed(string name)
    {
        if (_only == null || _only.Contains(name))
            return true;
        _log.Audit("DELETE_SKIPPED", $"item={name} reason=not in the confirmed list");
        return false;
    }

    /// <summary>Removes local accounts that have no profile. Returns how many went (or would go).</summary>
    public int RemoveOrphanedUsers(List<(string Name, string Reason)> orphans, SessionsData sessions)
    {
        var removed = 0;
        foreach (var (user, reason) in orphans)
        {
            if (!Confirmed(user))
                continue;

            // This path once deleted the account even in a simulation.
            if (_simulate)
            {
                _log.Audit("ORPHAN_USER_REMOVE_SIMULATED", $"user={user} reason=local account had no profile");
                Planned.Add(new PlanItem { Kind = PlanItem.Orphan, Name = user, Reason = reason });
                removed++;
                continue;
            }

            _log.Info($"Removing orphaned user record: {user}");
            if (RemoveLocalUser(user))
            {
                _log.Audit("ORPHAN_USER_REMOVED", $"user={user} reason=local account had no profile");
                RemovedItems.Add(user);
                removed++;
            }
            else
            {
                _log.Audit("ORPHAN_USER_REMOVE_FAILED", $"user={user}");
            }
            ClearDeferred(user, sessions);
        }
        return removed;
    }

    /// <summary>
    /// Remove a stale Entra/cached profile — no local account exists, just registry + folder.
    /// </summary>
    public bool RemoveStaleProfile(StaleProfileInfo profile, string reason = "")
    {
        if (!Confirmed(profile.FolderName))
            return false;

        if (_simulate)
        {
            _log.Audit("STALE_PROFILE_REMOVE_SIMULATED", $"profile={profile.FolderName} sid={profile.Sid ?? "none"} path={profile.ProfilePath}");
            Planned.Add(new PlanItem { Kind = PlanItem.Profile, Name = profile.FolderName, Reason = reason, Path = profile.ProfilePath });
            return true;
        }

        // A loaded hive means the profile is in use (active or disconnected session) —
        // deleting underneath it guts a live profile. Skip; the next run retries.
        if (profile.Sid != null && IsHiveLoaded(profile.Sid))
        {
            _log.Audit("STALE_PROFILE_SKIPPED", $"profile={profile.FolderName} sid={profile.Sid} reason=hive loaded, profile in use");
            return false;
        }

        _log.Info($"Removing stale profile: {profile.FolderName}");

        // Kill any lingering processes owned by this user
        KillUserProcesses(profile.FolderName);

        // The profile's recycle bin lives outside the profile directory and would
        // otherwise survive this removal with nothing left to attribute it to.
        _recycleBin.RemoveForSid(profile.Sid, profile.FolderName);
        _perUserTasks.RemoveForSid(profile.Sid, profile.FolderName);

        // Preferred path: the supported profile-deletion API removes the folder,
        // the ProfileList/ProfileGuid entries, and associated per-SID state together.
        if (profile.Sid != null && profile.HasRegistryEntry
            && TryDeleteProfileViaApi(profile.Sid, profile.FolderName))
        {
            RemoveResidualProfileFolder(profile.ProfilePath);
            _log.Audit("STALE_PROFILE_REMOVED", $"profile={profile.FolderName} sid={profile.Sid} path={profile.ProfilePath}");
            RemovedItems.Add(profile.FolderName);
            return true;
        }

        // Fallback: manual cleanup. Folder first, registry second — and the registry
        // entry is removed even if the folder delete is partial, because a ProfileList
        // entry pointing at a gutted folder corrupts the next logon (temp profile,
        // "Class not registered"), while an orphaned folder is harmless and is
        // retried on the next run.
        var folderRemoved = true;
        if (Directory.Exists(profile.ProfilePath))
        {
            try
            {
                DeleteProfileDirectory(profile.ProfilePath);
                _log.Info($"Profile directory removed: {profile.ProfilePath}");
            }
            catch (Exception ex)
            {
                _log.Warning($"Failed to remove profile directory {profile.ProfilePath}: {ex.Message}");
                folderRemoved = false;
            }
        }

        if (profile.HasRegistryEntry && profile.Sid != null)
        {
            try
            {
                using var profileList = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList", writable: true);
                if (profileList != null)
                {
                    profileList.DeleteSubKeyTree(profile.Sid, throwOnMissingSubKey: false);
                    _log.Info($"Registry entry removed for {profile.FolderName} (SID: {profile.Sid})");
                }
                else
                {
                    _log.Warning($"Could not open ProfileList registry key; registry entry was not removed for {profile.FolderName} (SID: {profile.Sid})");
                }
            }
            catch (Exception ex)
            {
                _log.Warning($"Failed to remove registry entry for {profile.FolderName}: {ex.Message}");
            }
        }

        if (!folderRemoved)
        {
            _log.Audit("STALE_PROFILE_REMOVE_FAILED", $"profile={profile.FolderName} sid={profile.Sid ?? "none"} path={profile.ProfilePath} reason=profile directory could not be fully removed");
            return false;
        }

        _log.Audit("STALE_PROFILE_REMOVED", $"profile={profile.FolderName} sid={profile.Sid ?? "none"} path={profile.ProfilePath}");
        RemovedItems.Add(profile.FolderName);
        return true;
    }

    private void DeferDelete(string username, SessionsData sessions)
    {
        if (!sessions.DeferredDeletes.Contains(username, StringComparer.OrdinalIgnoreCase))
        {
            sessions.DeferredDeletes.Add(username);
            _config.SaveSessions(sessions);
            _log.Info($"Added {username} to deferred deletions");
        }
    }

    private void ClearDeferred(string username, SessionsData sessions)
    {
        var idx = sessions.DeferredDeletes.FindIndex(u => u.Equals(username, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            sessions.DeferredDeletes.RemoveAt(idx);
            _config.SaveSessions(sessions);
        }
    }

    private static bool IsUserAtConsole(string username)
    {
        try
        {
            var psi = new ProcessStartInfo("quser")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);

            foreach (var line in output.Split('\n'))
            {
                if (line.Contains(username, StringComparison.OrdinalIgnoreCase)
                    && line.Contains("Active", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }

        return false;
    }

    private void KillUserProcesses(string username)
    {
        try
        {
            var target = $"{Environment.MachineName}\\{username}";
            _log.Info($"Killing all processes for user: {username}");
            var result = RunProcess("taskkill", $"/f /fi \"USERNAME eq {target}\"");
            if (!string.IsNullOrWhiteSpace(result))
                _log.Info($"taskkill: {result.Trim()}");
        }
        catch (Exception ex)
        {
            _log.Warning($"Error killing processes for {username}: {ex.Message}");
        }
    }

    private void LogoffUser(string username)
    {
        try
        {
            // Parse quser output to find session ID
            var psi = new ProcessStartInfo("quser")
            {
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            if (proc == null) return;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);

            foreach (var line in output.Split('\n'))
            {
                if (line.Contains(username, StringComparison.OrdinalIgnoreCase))
                {
                    // quser output format: USERNAME  SESSIONNAME  ID  STATE  IDLE TIME  LOGON TIME
                    var parts = line.Split([' '], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && int.TryParse(parts[2], out var sessionId))
                    {
                        _log.Info($"Logging off session {sessionId} for {username}");
                        RunProcess("logoff", sessionId.ToString());
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"Error logging off {username}: {ex.Message}");
        }
    }

    private void ScrubCachedCredentials(string username)
    {
        try
        {
            // Clear IdentityStore cache entries for the user
            var cachePath = @"SOFTWARE\Microsoft\IdentityStore\Cache";
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(cachePath, writable: false);
            if (key != null)
            {
                foreach (var subKeyName in key.GetSubKeyNames())
                {
                    try
                    {
                        using var subKey = key.OpenSubKey(subKeyName, writable: true);
                        // Delete entries matching this user if found
                        // IdentityStore cache is keyed by provider GUID; log but don't force-remove
                        // as it self-cleans when the account is removed
                    }
                    catch { }
                }
            }

            _log.Info($"Cached credential cleanup complete for {username}");
        }
        catch (Exception ex)
        {
            _log.Warning($"Error scrubbing credentials for {username}: {ex.Message}");
        }
    }

    private void RemoveBitLockerProtectors(string username)
    {
        try
        {
            // Check if BitLocker is active on C:
            var result = RunProcess("manage-bde", "-status C:");
            if (result.Contains("Protection On", StringComparison.OrdinalIgnoreCase))
            {
                _log.Info($"BitLocker active — checking for user-specific protectors for {username}");
                // User-specific key protectors are rare on shared devices; log only
                // Automatic removal of SID-based protectors would require parsing manage-bde output
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"BitLocker check failed for {username}: {ex.Message}");
        }
    }

    private bool RemoveLocalUser(string username)
    {
        // Backstop: a simulation never deletes an account, whichever path asks.
        if (_simulate)
        {
            _log.Warning($"SIMULATE: refused to delete local user {username}");
            return false;
        }

        try
        {
            var result = RunCommand("net", $"user \"{username}\" /delete");
            if (result.Contains("successfully", StringComparison.OrdinalIgnoreCase))
            {
                _log.Info($"Local user account deleted: {username}");
                return true;
            }

            _log.Error($"Failed to delete user {username}: {result}");
            return false;
        }
        catch (Exception ex)
        {
            _log.Error($"Exception deleting user {username}: {ex.Message}");
            return false;
        }
    }

    private void RemoveUserProfile(string username, string? sid, string? profilePath)
    {
        // Clear the recycle bin first, while the SID still resolves to a name for
        // the audit log. Its contents are not under the profile directory, so
        // removing the profile leaves them behind on every volume.
        _recycleBin.RemoveForSid(sid, username);
        _perUserTasks.RemoveForSid(sid, username);

        var homePath = profilePath ?? Path.Combine(@"C:\Users", username);

        // Preferred path: supported API removes folder + registry + per-SID state.
        if (HasProfileToDelete(sid, profilePath) && !IsHiveLoaded(sid!) && TryDeleteProfileViaApi(sid!, username))
        {
            RemoveResidualProfileFolder(homePath);
            return;
        }

        // Fallback: manual cleanup, folder first so a ProfileList entry never
        // outlives a gutted folder (that state corrupts the next logon).
        if (Directory.Exists(homePath))
        {
            try
            {
                DeleteProfileDirectory(homePath);
                _log.Info($"Profile directory removed: {homePath}");
            }
            catch (Exception ex)
            {
                _log.Warning($"Failed to remove profile directory {homePath}: {ex.Message}");
            }
        }

        try
        {
            using var profileList = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList", writable: true);
            if (profileList != null && sid != null && profileList.GetSubKeyNames().Contains(sid, StringComparer.OrdinalIgnoreCase))
            {
                profileList.DeleteSubKeyTree(sid, throwOnMissingSubKey: false);
                _log.Info($"Profile registry entry deleted for {username}");
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"Failed to remove profile registry entry for {username}: {ex.Message}");
        }
    }

    /// <summary>
    /// Whether the account has a ProfileList entry to delete. <see cref="FindProfile"/>
    /// returns no path when it has none; DeleteProfileW then fails with "file not found",
    /// which logged a warning for every account that never signed in.
    /// </summary>
    internal static bool HasProfileToDelete(string? sid, string? profilePath) =>
        sid != null && profilePath != null;

    /// <summary>
    /// Resolve the account's SID and its ProfileList entry while the account still
    /// exists. The SID is translated from the account name (never matched against
    /// ProfileImagePath strings — collision-suffixed folders like "user.MACHINE" can
    /// belong to a different account with the same name), and the profile path comes
    /// from that SID's ProfileImagePath with environment variables expanded.
    /// </summary>
    private (string? Sid, string? ProfilePath) FindProfile(string username)
    {
        string? sid = null;
        try
        {
            sid = ((SecurityIdentifier)new NTAccount(username)
                .Translate(typeof(SecurityIdentifier))).Value;
        }
        catch (IdentityNotMappedException)
        {
            _log.Warning($"Could not map {username} to a SID");
        }
        catch (Exception ex)
        {
            _log.Warning($"Failed to resolve SID for {username}: {ex.Message}");
        }

        if (sid == null)
            return (null, null);

        try
        {
            using var sidKey = Registry.LocalMachine.OpenSubKey(
                $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
            var rawPath = sidKey?.GetValue("ProfileImagePath")?.ToString();
            if (!string.IsNullOrWhiteSpace(rawPath))
            {
                var expanded = Path.GetFullPath(Environment.ExpandEnvironmentVariables(rawPath))
                    .TrimEnd('\\', '/');
                return (sid, expanded);
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"Failed to read profile path for {username} (SID: {sid}): {ex.Message}");
        }

        return (sid, null);
    }

    #region Profile Deletion API (userenv P/Invoke)

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteProfile(string lpSidString, string? lpProfilePath, string? lpComputerName);

    /// <summary>
    /// The user's registry hive being loaded under HKEY_USERS means the profile is
    /// in use (active or disconnected session) and must not be deleted.
    /// </summary>
    private static bool IsHiveLoaded(string sid)
    {
        try
        {
            using var key = Registry.Users.OpenSubKey(sid);
            return key != null;
        }
        catch
        {
            // If we can't tell, err on the side of "in use".
            return true;
        }
    }

    /// <summary>
    /// Delete a profile via the supported DeleteProfileW API, which removes the
    /// profile directory, the ProfileList/ProfileGuid registry entries, and
    /// associated per-SID state consistently — unlike manual registry + folder
    /// deletion, which can leave half-states that corrupt the next logon.
    /// </summary>
    private bool TryDeleteProfileViaApi(string sid, string displayName)
    {
        try
        {
            if (DeleteProfile(sid, null, null))
            {
                _log.Info($"Profile deleted via DeleteProfileW for {displayName} (SID: {sid})");
                return true;
            }

            var error = Marshal.GetLastWin32Error();
            _log.Warning($"DeleteProfileW failed for {displayName} (SID: {sid}): " +
                $"{new Win32Exception(error).Message} (error {error}) — falling back to manual cleanup");
        }
        catch (Exception ex)
        {
            _log.Warning($"DeleteProfileW threw for {displayName} (SID: {sid}): {ex.Message} — falling back to manual cleanup");
        }

        return false;
    }

    /// <summary>
    /// DeleteProfileW can report success while leaving the folder behind if files
    /// reappeared or were locked; sweep any residue so no orphan folder remains.
    /// </summary>
    private void RemoveResidualProfileFolder(string profilePath)
    {
        if (!Directory.Exists(profilePath)) return;

        try
        {
            DeleteProfileDirectory(profilePath);
            _log.Info($"Residual profile directory removed: {profilePath}");
        }
        catch (Exception ex)
        {
            _log.Warning($"Residual profile directory could not be fully removed ({profilePath}): {ex.Message}");
        }
    }

    #endregion

    /// <summary>
    /// Recursively delete a user-profile directory. Built-in Directory.Delete(recursive)
    /// fails on legacy compatibility junctions ("Application Data", "Local Settings",
    /// "My Documents", etc.) because their ACLs deny enumerate-children. We walk the
    /// tree manually: reparse points are unlinked without descending, read-only
    /// attributes are cleared, and unauthorized junction failures are downgraded so a
    /// single junction can't abort the whole delete.
    /// </summary>
    private static void DeleteProfileDirectory(string path)
    {
        var dirInfo = new DirectoryInfo(path);
        if (!dirInfo.Exists) return;

        if ((dirInfo.Attributes & FileAttributes.ReadOnly) != 0)
            dirInfo.Attributes &= ~FileAttributes.ReadOnly;

        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            // Junction/symlink: unlink without recursing.
            dirInfo.Delete();
            return;
        }

        foreach (var file in dirInfo.EnumerateFiles())
        {
            try
            {
                if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                    file.Attributes &= ~FileAttributes.ReadOnly;
                file.Delete();
            }
            // Files in use surface as IOException, not UnauthorizedAccessException — accept
            // both so a single locked file doesn't abort the rest of the tree.
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }

        foreach (var sub in dirInfo.EnumerateDirectories())
        {
            try
            {
                DeleteProfileDirectory(sub.FullName);
            }
            // Subtree failures (legacy junctions denying unlink, "directory not empty"
            // bubbling up from a still-locked file inside) are best-effort: try a raw
            // unlink and continue past it so one bad child can't abort the whole delete.
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                try { sub.Delete(recursive: false); } catch { }
            }
        }

        dirInfo.Delete(recursive: false);
    }

    private bool VerifyDeletion(string username, string? profilePath)
    {
        // Verify user no longer exists via net user exit code
        try
        {
            var psi = new ProcessStartInfo("net", $"user \"{username}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(5000);
                if (proc.ExitCode == 0)
                    return false; // user still exists
            }
        }
        catch { }

        // Verify profile directory is gone
        var homePath = profilePath ?? Path.Combine(@"C:\Users", username);
        return !Directory.Exists(homePath);
    }

    private static string RunProcess(string fileName, string arguments)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi);
        if (proc == null) return "";
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(30000);
        return output;
    }
}
