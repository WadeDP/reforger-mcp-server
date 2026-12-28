using System.Text.RegularExpressions;

namespace ReforgerMcp;

// Arguments that keep a named instance's server and clients apart from other editors'.
// The stock plugins append their "parameters" setting last, and the engine uses the last value of a repeated option.
internal static partial class GameIsolation
{
    internal const string Marker = "reforgerMcp";
    [GeneratedRegex("\\s*-reforgerMcp \\S+(?: -nothrow)?(?: -window -nofocus -forceupdate)? -profile \"[^\"]*\"(?: -(?:addr|client) 127\\.0\\.0\\.1:[0-9]+)?")] private static partial Regex Managed();

    internal static string Apply(string parameters, ManagedInstance instance, string profile, string? option, int port)
    {
        var added = $"-{Marker} {instance.Name} {GameWindows.NoThrow}{(profile == "server" ? "" : " " + GameWindows.Background)} -profile \"{Path.Combine(instance.Directory, profile).Replace('\\', '/')}\"" +
            (option is null ? "" : $" -{option} 127.0.0.1:{port}");
        var own = Managed().Replace(parameters, "").Trim();
        return own.Length == 0 ? added : own + " " + added;
    }

    // For editors without a name, whose other launch settings stay as they are.
    internal static string Quiet(string parameters, bool client)
    {
        var present = parameters.Split(' ');
        var added = (client ? GameWindows.NoThrow + " " + GameWindows.Background : GameWindows.NoThrow).Split(' ').Except(present, StringComparer.OrdinalIgnoreCase);
        return string.Join(' ', added.Prepend(parameters)).Trim();
    }
}
