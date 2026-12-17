using ManageUsers.Models;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ManageUsers.Services;

/// <summary>
/// Reads Config.yaml the way a run does: missing means "no file". A file
/// that is there but untrusted or unparsable is also flagged, because what it protects is
/// unknown and a run then deletes nothing. The message says which. Shared so the app shows exactly what a run uses.
/// </summary>
public static class ConfigFileReader
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(NullNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    /// <param name="Unusable">The file is there, but it is untrusted or does not parse.</param>
    public sealed record Result(ConfigFile? File, string? Info, string? Warning, bool Unusable = false);

    public static Result Read(FileTrust trust, string? path = null)
    {
        path ??= AppConstants.ConfigYamlPath;
        if (!System.IO.File.Exists(path))
            return new Result(null, $"Config file not found: {path}", null);

        var reason = trust.WhyUntrusted(path);
        if (reason != null)
            return new Result(null, null,
                $"Ignoring Config.yaml because a non-administrator could have written it: {reason}. " +
                "Replace it as an administrator, or reinstall ManageUsers to reset the folder's permissions. Nothing is deleted until then.", Unusable: true);

        try
        {
            return new Result(Deserializer.Deserialize<ConfigFile>(System.IO.File.ReadAllText(path)), null, null);
        }
        catch (Exception ex)
        {
            return new Result(null, null, $"Failed to parse Config.yaml: {ex.Message} — nothing is deleted until it is fixed", Unusable: true);
        }
    }
}
