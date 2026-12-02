using System.Reflection;

[assembly: AssemblyVersion(Release.Version + ".0")]
[assembly: AssemblyFileVersion(Release.Version + ".0")]
[assembly: AssemblyInformationalVersion(Release.Version)]

internal static class Release
{
    internal const string Version = "0.0.1";
}
