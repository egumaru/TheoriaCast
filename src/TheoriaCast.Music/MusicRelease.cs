using System.Reflection;

namespace TheoriaCast.Music;

public sealed record MusicRelease(string Product, string Version, string Build)
{
    public string? Revision { get; init; }

    public static MusicRelease Of(Assembly assembly)
    {
        var name = assembly.GetName();
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = info?.Split('+')[0] ?? name.Version!.ToString(3);
        // The SDK appends the Git SHA to InformationalVersion. Never substitute the build GUID.
        var candidate = info?.Split('+', 2).ElementAtOrDefault(1)?.Split('.').Last();
        return new(name.Name!, version, assembly.ManifestModule.ModuleVersionId.ToString("N"))
        {
            Revision = candidate is { Length: 40 or 64 } && candidate.All(Uri.IsHexDigit)
                ? candidate.ToLowerInvariant() : null
        };
    }
}
