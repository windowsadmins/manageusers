using System.Security.Principal;
using ManageUsers.Models;
using ManageUsers.Services;
using Xunit;

namespace ManageUsers.Tests;

/// <summary>Protected SIDs, and a Config.yaml that cannot be parsed, both stop deletions.</summary>
public sealed class ProtectionTests : IDisposable
{
    private const string AdministratorsSid = "S-1-5-32-544";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("manageusers-protection-");
    private readonly LogService _log;
    private readonly List<string> _commands = [];

    public ProtectionTests()
    {
        _log = new LogService(_dir.FullName);
    }

    public void Dispose()
    {
        _log.Dispose();
        try { _dir.Delete(recursive: true); } catch { }
    }

    private PolicyConfig Load(string yaml)
    {
        var path = Path.Combine(_dir.FullName, "Config.yaml");
        File.WriteAllText(path, yaml);
        var trust = new FileTrust(
        [
            new SecurityIdentifier("S-1-5-18"),
            new SecurityIdentifier(AdministratorsSid),
            new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"),
            WindowsIdentity.GetCurrent().User!
        ]);
        var empty = DictionarySettingsSource.Empty;
        return new ConfigService(_log, null, empty, empty, trust) { ConfigPath = path }.LoadPolicyConfig();
    }

    [Fact]
    public void ConfigThatDoesNotParseIsUnusable()
    {
        Assert.True(Load("exclusions: [unclosed").Unusable);
    }

    [Fact]
    public void FilesANonAdministratorCouldHaveWrittenStopDeletions()
    {
        var config = Path.Combine(_dir.FullName, "Config.yaml");
        var sessions = Path.Combine(_dir.FullName, "Sessions.yaml");
        File.WriteAllText(config, "exclusions: [svc-backup]");
        File.WriteAllText(sessions, "Exclusions: [svc-backup]");
        var empty = DictionarySettingsSource.Empty;
        var service = new ConfigService(_log, null, empty, empty, new FileTrust([])) { ConfigPath = config, SessionsPath = sessions };

        Assert.True(service.LoadPolicyConfig().Unusable);
        Assert.True(service.LoadSessions().Unusable);
    }

    [Fact]
    public void MissingFilesAreNotUnusable()
    {
        var empty = DictionarySettingsSource.Empty;
        var missing = Path.Combine(_dir.FullName, "missing.yaml");
        var service = new ConfigService(_log, null, empty, empty, new FileTrust([])) { ConfigPath = missing, SessionsPath = missing };

        Assert.False(service.LoadPolicyConfig().Unusable);
        Assert.False(service.LoadSessions().Unusable);
    }

    [Fact]
    public void ConfigThatParsesIsUsable()
    {
        var config = Load("protected_sids: [S-1-12-1-1-2-3-4]");

        Assert.False(config.Unusable);
        Assert.Equal(["S-1-12-1-1-2-3-4"], config.ProtectedSids);
    }

    [Fact]
    public void ProtectedSidsAreReadFromConfigFile()
    {
        var file = new ConfigFile { ProtectedSids = ["S-1-12-1-1-2-3-4"] };
        var result = SettingsResolver.Resolve(DictionarySettingsSource.Empty, DictionarySettingsSource.Empty, file);

        Assert.Equal(["S-1-12-1-1-2-3-4"], result.Config.ProtectedSids);
        Assert.Equal(SettingSource.ConfigFile, result.Sources[SettingsResolver.ProtectedSids]);
    }

    [Fact]
    public void EntriesThatAreNotSidsAreDropped()
    {
        var sids = new ConfigService(_log).GetProtectedSids([" s-1-12-1-1-2-3-4 ", "jsmith", ""]);

        Assert.Equal("s-1-12-1-1-2-3-4", Assert.Single(sids));
        Assert.Contains("S-1-12-1-1-2-3-4", sids);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void UnusableConfigDeletesNothingEvenWithForceOrAtEndOfTerm(bool force, bool endOfTerm)
    {
        var config = new PolicyConfig
        {
            Unusable = true,
            Policies = [new PolicyRule { Name = "All", Match = new MatchCriteria { Usage = "." }, DurationDays = 0, ForceAtEndOfTerm = true }]
        };

        var policy = new PolicyService(_log, config).Calculate(new InventoryData { Usage = "Shared" }, endOfTerm, force);

        Assert.Equal(-1, policy.DurationDays);
        Assert.False(policy.ForceTermDeletion);
    }

    [Fact]
    public void DeferredDeletionIsDroppedOnceThePersonIsProtected()
    {
        var sessions = new SessionsData { DeferredDeletes = ["Administrators", "lab01"] };
        var service = new UserDeletionService(_log, new ConfigService(_log), simulate: true);

        service.ProcessDeferredDeletions(sessions, [], [AdministratorsSid]);

        Assert.Equal(["lab01"], service.Planned.Select(p => p.Name));
        Assert.Equal(["Administrators", "lab01"], sessions.DeferredDeletes);
    }
}
