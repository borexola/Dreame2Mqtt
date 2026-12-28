using System.Reflection;

namespace Dreame2Mqtt.Core;

public static class AppVersion
{
    /// <summary>The version the build was given with -p:Version, without the commit suffix.</summary>
    public static string Current { get; } = Read();

    private static string Read()
    {
        var version = typeof(AppVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+');
        return plus < 0 ? version : version[..plus];
    }
}
