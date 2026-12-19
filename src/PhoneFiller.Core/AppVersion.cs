using System.Reflection;

namespace PhoneFiller.Core;

/// <summary>The app version, from &lt;Version&gt; in Directory.Build.props (the single source of truth).</summary>
public static class AppVersion
{
    public static string Current { get; } =
        (typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];
}
