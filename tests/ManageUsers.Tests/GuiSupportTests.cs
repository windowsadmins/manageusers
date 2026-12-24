using ManageUsers.Models;
using ManageUsers.Services;
using Microsoft.Win32;
using Xunit;

namespace ManageUsers.Tests;

/// <summary>The shared logic the Managed Users Cleanup app relies on.</summary>
public class GuiSupportTests
{
    private static ResolvedSettings ResolveEncoded(string name, object value)
    {
        var (encoded, _) = MachineSettingsStore.Encode(value);
        var machine = new DictionarySettingsSource(new Dictionary<string, object> { [name] = encoded });
        return SettingsResolver.Resolve(DictionarySettingsSource.Empty, machine, null);
    }

    [Fact]
    public void EverySettingTheAppSavesReadsBackTheSame()
    {
        var rules = new List<PolicyRule>
        {
            new() { Name = "Kiosks", Match = new MatchCriteria { Catalog = "^Kiosk$" }, DurationDays = 1, Strategy = "creation_only" },
            new() { Name = "Labs: shared", Match = new MatchCriteria { Usage = "^Shared$", Room = "A[0-9]+" }, DurationDays = -1, ForceAtEndOfTerm = true }
        };

        var result = ResolveEncoded("Policies", rules);
        Assert.Empty(result.Notes);
        Assert.Equal(SettingSource.MachineSettings, result.Sources["Policies"]);
        Assert.Collection(result.Config.Policies,
            r =>
            {
                Assert.Equal("Kiosks", r.Name);
                Assert.Equal("^Kiosk$", r.Match.Catalog);
                Assert.Null(r.Match.Usage);
                Assert.Equal(1, r.DurationDays);
                Assert.Equal("creation_only", r.Strategy);
            },
            r =>
            {
                Assert.Equal("Labs: shared", r.Name);
                Assert.Equal("A[0-9]+", r.Match.Room);
                Assert.Equal(-1, r.DurationDays);
                Assert.True(r.ForceAtEndOfTerm);
            });

        Assert.Equal(["svc-a", "svc b"], ResolveEncoded("Exclusions", new List<string> { "svc-a", "svc b" }).Config.Exclusions);
        Assert.True(ResolveEncoded("DeleteAdmins", true).Config.DeleteAdmins);
        Assert.False(ResolveEncoded("DeleteAdmins", false).Config.DeleteAdmins);
        Assert.Equal(["old"], ResolveEncoded("DeletableAdmins", new List<string> { "old" }).Config.DeletableAdmins);
        Assert.Equal(9, ResolveEncoded("DefaultPolicyDurationDays", 9).Config.DefaultPolicy.DurationDays);
        Assert.Equal("creation_only", ResolveEncoded("DefaultPolicyStrategy", "creation_only").Config.DefaultPolicy.Strategy);
        Assert.True(ResolveEncoded("DefaultPolicyForceAtEndOfTerm", true).Config.DefaultPolicy.ForceAtEndOfTerm);
        var dates = ResolveEncoded("EndOfTermDates", new List<TermDate> { new() { Month = 6, Day = 15 } }).Config.EndOfTermDates;
        Assert.Equal((6, 15), (Assert.Single(dates).Month, dates[0].Day));
        Assert.Equal(@"D:\inv.yaml", ResolveEncoded("InventoryPath", @"D:\inv.yaml").InventoryPath);
    }

    [Fact]
    public void ValuesAreWrittenAsReadableRegistryTypes()
    {
        Assert.Equal(RegistryValueKind.DWord, MachineSettingsStore.Encode(true).Kind);
        Assert.Equal(RegistryValueKind.DWord, MachineSettingsStore.Encode(28).Kind);
        Assert.Equal(RegistryValueKind.String, MachineSettingsStore.Encode("x").Kind);
        Assert.Equal(RegistryValueKind.MultiString, MachineSettingsStore.Encode(new List<string> { "a" }).Kind);
        var (dates, kind) = MachineSettingsStore.Encode(new List<TermDate> { new() { Month = 4, Day = 30 } });
        Assert.Equal(RegistryValueKind.MultiString, kind);
        Assert.Equal(new[] { "4-30" }, (string[])dates);
        var (rules, _) = MachineSettingsStore.Encode(new List<PolicyRule> { new() { Name = "A", DurationDays = 3 } });
        Assert.Contains("- name: A", (string[])rules);
    }

    [Fact]
    public void LiveRunIsLimitedToTheConfirmedNames()
    {
        Assert.Equal(["--live", "--only", "lab01", "--only", "Old Profile"],
            CliCommand.LiveConfirmed(["lab01", "Old Profile", " "]));
        Assert.Throws<ArgumentException>(() => CliCommand.LiveConfirmed([]));
        Assert.Equal(["--simulate"], CliCommand.Simulate());
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("two words", "\"two words\"")]
    [InlineData("", "\"\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\dir with space\", "\"C:\\dir with space\\\\\"")]
    [InlineData(@"C:\no\space", @"C:\no\space")]
    public void ArgumentsAreQuotedForTheCRuntime(string arg, string expected)
    {
        Assert.Equal(expected, CliCommand.Quote(arg));
    }

    [Theory]
    [InlineData("[2026-10-06 03:00:01] ERROR Fatal error: x", LogLineLevel.Error)]
    [InlineData("[2026-10-06 03:00:01] WARN  Ignoring Config.yaml", LogLineLevel.Warning)]
    [InlineData("[2026-10-06 03:00:01] INFO  USER_DELETED | user=lab01 sid=S-1", LogLineLevel.Audit)]
    [InlineData("[2026-10-06 03:00:01] INFO  USER_DELETE_FAILED | user=lab01", LogLineLevel.Error)]
    [InlineData("[2026-10-06 03:00:01] INFO  ========================================", LogLineLevel.Header)]
    [InlineData("[2026-10-06 03:00:01] INFO  Found 3 user(s)", LogLineLevel.Info)]
    [InlineData("[2026-10-06 03:00:01] INFO  WARNING is only a word here", LogLineLevel.Info)]
    public void LogLinesAreColouredByLevel(string line, LogLineLevel expected)
    {
        Assert.Equal(expected, LogLevels.Of(line));
    }

    [Fact]
    public void PlanRoundTripsThroughJson()
    {
        var plan = new SimulationPlan
        {
            Generated = new DateTimeOffset(2026, 10, 6, 3, 0, 0, TimeSpan.FromHours(-7)),
            Items =
            [
                new PlanItem { Kind = PlanItem.Account, Name = "lab01", Reason = "created 40d ago" },
                new PlanItem { Kind = PlanItem.Profile, Name = "old.DEVICE", Reason = "stale", Path = @"C:\Users\old.DEVICE" }
            ]
        };

        var back = SimulationPlan.FromJson(plan.ToJson());

        Assert.NotNull(back);
        Assert.Equal(plan.Generated, back.Generated);
        Assert.Equal(["lab01", "old.DEVICE"], back.Items.Select(i => i.Name));
        Assert.Equal(@"C:\Users\old.DEVICE", back.Items[1].Path);
        Assert.Null(SimulationPlan.FromJson("not json"));
    }

    [Theory]
    [InlineData("4-30", true, 4, 30)]
    [InlineData("12/31", true, 12, 31)]
    [InlineData("2-29", true, 2, 29)]
    [InlineData("2-30", false, 0, 0)]
    [InlineData("13-1", false, 0, 0)]
    [InlineData("April 30", false, 0, 0)]
    public void TermDatesParse(string text, bool ok, int month, int day)
    {
        Assert.Equal(ok, TermDateText.TryParse(text, out var m, out var d));
        if (ok) Assert.Equal((month, day), (m, d));
    }

    [Fact]
    public void PrefsAreEditableUnlessPolicySetsThem()
    {
        // Elevation is no longer part of the decision: an unelevated app edits and asks at Save.
        Assert.True(PrefsElevation.CanEdit(isPolicyManaged: false));
        Assert.False(PrefsElevation.CanEdit(isPolicyManaged: true));
    }

    [Fact]
    public void SaveRunsTheAppElevatedAndHeadlessOnAPayloadPipe()
    {
        var pipe = PrefsElevation.NewPipeName();
        var start = PrefsElevation.BuildApplySettings(@"C:\Program Files\ManageUsers\Managed Users Cleanup.exe", pipe);
        Assert.Equal("runas", start.Verb);
        Assert.True(start.UseShellExecute);
        Assert.Equal($"--apply-settings {pipe}", start.Arguments);
        Assert.Throws<ArgumentException>(() => PrefsElevation.BuildApplySettings("app.exe", @"C:\Temp\p.json"));

        Assert.True(PrefsElevation.IsApplySettings(["--apply-settings", pipe], out var name));
        Assert.Equal(pipe, name);
        Assert.True(PrefsElevation.IsApplySettings(["--apply-settings", @"\\server\pipe\other"], out name));
        Assert.Null(name);
        Assert.True(PrefsElevation.IsApplySettings(["--apply-settings"], out name));
        Assert.Null(name);
        Assert.False(PrefsElevation.IsApplySettings([], out _));
    }

    [Fact]
    public async Task PayloadTravelsOverThePipeAndNeverTouchesDisk()
    {
        var name = PrefsElevation.NewPipeName();
        var json = SettingsPayload.Serialize(EveryValue());
        await using var server = PrefsElevation.CreatePayloadPipe(name);

        var reader = Task.Run(() => PrefsElevation.ReceivePayload(name, TimeSpan.FromSeconds(10)));
        await server.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await PrefsElevation.SendPayloadAsync(server, json, CancellationToken.None);

        Assert.Equal(json, await reader.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void WriterGivesUpWhenNoPipeIsThere() =>
        Assert.Null(PrefsElevation.ReceivePayload(PrefsElevation.NewPipeName(), TimeSpan.FromMilliseconds(200)));

    private static Dictionary<string, object?> EveryValue() => new()
    {
        [SettingsResolver.Exclusions] = new List<string> { "svc-a", "svc b" },
        [SettingsResolver.ProtectedSids] = new List<string> { "S-1-12-1-1-2-3-4" },
        [SettingsResolver.DeleteAdmins] = true,
        [SettingsResolver.DeletableAdmins] = new List<string>(),
        [SettingsResolver.Policies] = new List<PolicyRule>
        {
            new() { Name = "Kiosks", Match = new MatchCriteria { Catalog = "^Kiosk$" }, DurationDays = -1, Strategy = "creation_only", ForceAtEndOfTerm = true }
        },
        [SettingsResolver.DefaultPolicyDurationDays] = 14,
        [SettingsResolver.DefaultPolicyStrategy] = "creation_only",
        [SettingsResolver.DefaultPolicyForceAtEndOfTerm] = false,
        [SettingsResolver.EndOfTermDates] = new List<TermDate> { new() { Month = 4, Day = 30 } },
        [SettingsResolver.InventoryPath] = null
    };

    [Fact]
    public void PayloadRoundTripsEverySetting()
    {
        var back = SettingsPayload.Deserialize(SettingsPayload.Serialize(EveryValue()));

        Assert.Equal(SettingsResolver.AllSettingNames.Order(), back.Keys.Order());
        Assert.Equal(["svc-a", "svc b"], Assert.IsType<List<string>>(back[SettingsResolver.Exclusions]));
        Assert.Equal(["S-1-12-1-1-2-3-4"], Assert.IsType<List<string>>(back[SettingsResolver.ProtectedSids]));
        Assert.Equal(true, back[SettingsResolver.DeleteAdmins]);
        Assert.Empty(Assert.IsType<List<string>>(back[SettingsResolver.DeletableAdmins]));
        var rule = Assert.Single(Assert.IsType<List<PolicyRule>>(back[SettingsResolver.Policies]));
        Assert.Equal(("Kiosks", "^Kiosk$", -1, "creation_only", true), (rule.Name, rule.Match.Catalog, rule.DurationDays, rule.Strategy, rule.ForceAtEndOfTerm));
        Assert.Equal(14, back[SettingsResolver.DefaultPolicyDurationDays]);
        Assert.Equal("creation_only", back[SettingsResolver.DefaultPolicyStrategy]);
        Assert.Equal(false, back[SettingsResolver.DefaultPolicyForceAtEndOfTerm]);
        var date = Assert.Single(Assert.IsType<List<TermDate>>(back[SettingsResolver.EndOfTermDates]));
        Assert.Equal((4, 30), (date.Month, date.Day));
        Assert.Null(back[SettingsResolver.InventoryPath]);

        // What the headless writer hands the store encodes the same as a direct save.
        foreach (var (name, value) in back.Where(kv => kv.Value != null))
            Assert.Empty(ResolveEncoded(name, value!).Notes);
    }

    [Theory]
    [InlineData("""{"Unknown": 1}""")]
    [InlineData("""{"DefaultPolicyDurationDays": 5000}""")]
    [InlineData("""{"DefaultPolicyStrategy": "whenever"}""")]
    [InlineData("""{"Exclusions": ["ok", " "]}""")]
    [InlineData("""{"Exclusions": "not a list"}""")]
    [InlineData("""{"EndOfTermDates": [{"Month": 2, "Day": 30}]}""")]
    [InlineData("""{"Policies": [{"Name": "x", "Match": {}, "DurationDays": 1, "Strategy": "bad"}]}""")]
    [InlineData("""not json""")]
    public void PayloadRejectsWhatTheEditorsWouldNotAllow(string json) =>
        Assert.Throws<InvalidDataException>(() => SettingsPayload.Deserialize(json));

    [Fact]
    public void HeadlessWriterSkipsPolicySetKeys()
    {
        var policy = new DictionarySettingsSource(new Dictionary<string, object>
        {
            [SettingsResolver.Exclusions] = new[] { "from-policy" },
            [SettingsResolver.DeleteAdmins] = 0
        });
        IReadOnlyDictionary<string, object?>? written = null;

        var code = SettingsPayload.Apply(SettingsPayload.Serialize(EveryValue()), policy, values => written = values);

        Assert.Equal(SettingsPayload.Saved, code);
        Assert.NotNull(written);
        Assert.DoesNotContain(SettingsResolver.Exclusions, written!.Keys);
        Assert.DoesNotContain(SettingsResolver.DeleteAdmins, written.Keys);
        Assert.Equal(SettingsResolver.AllSettingNames.Count - 2, written.Count);
    }

    [Fact]
    public void HeadlessWriterRefusesAnInvalidOrMissingPayloadAndReportsAFailedWrite()
    {
        var called = false;
        Assert.Equal(SettingsPayload.InvalidPayload,
            SettingsPayload.Apply("""{"DefaultPolicyDurationDays": -5}""", DictionarySettingsSource.Empty, _ => called = true));
        Assert.Equal(SettingsPayload.InvalidPayload, SettingsPayload.Apply(null, DictionarySettingsSource.Empty, _ => called = true));
        Assert.False(called);

        Assert.Equal(SettingsPayload.WriteFailed,
            SettingsPayload.Apply("""{"DeleteAdmins": true}""", DictionarySettingsSource.Empty, _ => throw new UnauthorizedAccessException()));
    }

    [Fact]
    public void CliIsFoundBesideTheApp()
    {
        var root = Directory.CreateTempSubdirectory("manageusers-find-");
        try
        {
            var cli = Path.Combine(root.FullName, "manageusers.exe");
            File.WriteAllText(cli, "");
            var found = CliCommand.Find(root.FullName);
            // The real install folder wins when this machine has ManageUsers installed.
            if (!File.Exists(Path.Combine(AppConstants.InstallDir, AppConstants.CliExecutableName)))
                Assert.Equal(cli, found);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
