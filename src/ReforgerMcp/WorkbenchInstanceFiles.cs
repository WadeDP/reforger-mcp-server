using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace ReforgerMcp;

// Prepares the private profile and settings of a named instance before Workbench starts.
internal static class WorkbenchInstanceFiles
{
    private const string RegistryPath = @"Software\Bohemia Interactive\Arma Reforger Workbench";
    // History of other sessions: large, and it would reopen another project's documents.
    private static readonly HashSet<string> SkippedKeys = new(["layoutsWindow", "RecentFiles"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SkippedValues = new(["lastSessionFilePath"], StringComparer.OrdinalIgnoreCase);

    internal static void Prepare(ManagedInstance instance, string? sharedProfile)
    {
        RuntimeAdapter.CheckPath(instance.SettingsFile);
        Directory.CreateDirectory(instance.ProfileDirectory);
        string settings;
        if (File.Exists(instance.SettingsFile)) settings = File.ReadAllText(instance.SettingsFile);
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
            settings = key is null ? "" : ImportSettings(key);
        }
        WorkbenchInstances.WriteAtomically(instance.SettingsFile, WithNetApi(settings, instance.Port));
        if (sharedProfile is not null) CopyScripts(sharedProfile, instance.ProfileDirectory);
        // Installed before startup, so the first compilation already contains the adapter.
        RuntimeAdapter.Install(instance.ProfileDirectory);
    }

    // Mirrors profile scripts, removing only files a previous launch copied. The adapter is installed separately.
    internal static void CopyScripts(string sharedProfile, string profile)
    {
        var source = Path.Combine(sharedProfile, "scripts");
        var target = Path.Combine(profile, "scripts");
        var manifest = Path.Combine(profile, "ReforgerMcp", "copied-scripts.txt");
        var adapter = Path.GetRelativePath(profile, Path.GetDirectoryName(RuntimeAdapter.PathIn(profile))!);
        adapter = Path.GetRelativePath("scripts", adapter) + Path.DirectorySeparatorChar;
        var files = !Directory.Exists(source) ? [] : Directory.GetFiles(source, "*", new EnumerationOptions
            { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(f => Path.GetRelativePath(source, f))
            .Where(f => !f.StartsWith(adapter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (File.Exists(manifest))
            foreach (var old in File.ReadAllLines(manifest).Except(files, StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.GetFullPath(Path.Combine(target, old));
                if (path.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) File.Delete(path);
            }
        foreach (var file in files)
        {
            var destination = Path.Combine(target, file);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(source, file), destination, true);
        }
        WorkbenchInstances.WriteAtomically(manifest, string.Join('\n', files));
    }

    internal static string WithNetApi(string settings, int port)
    {
        var lines = settings.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var section = lines.FindIndex(l => l.Trim() == "[Workbench]");
        if (section < 0)
        {
            if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            lines.Add("[Workbench]");
            section = lines.Count - 1;
        }
        void Set(string name, string value, bool onlyExisting = false)
        {
            for (var i = section + 1; i < lines.Count && !lines[i].StartsWith('['); i++)
                if (lines[i].StartsWith(name + "=", StringComparison.Ordinal)) { lines[i] = name + "=" + value; return; }
            if (!onlyExisting) lines.Insert(section + 1, name + "=" + value);
        }
        Set("NetAPI_Port", port.ToString(CultureInfo.InvariantCulture));
        Set("NetAPI_Enabled", "1");
        Set("LSP_Enabled", "0", onlyExisting: true); // Its port is shared; external editors keep using the main editor.
        return string.Join('\n', lines).TrimEnd('\n') + "\n";
    }

    // Converts QSettings' registry storage to its INI format. Both hold the same serialized
    // strings (including @ByteArray(...)), so only the container's escaping differs.
    internal static string ImportSettings(RegistryKey root)
    {
        var sections = new List<(string Name, StringBuilder Text)>();
        void Values(RegistryKey key, string prefix, StringBuilder output)
        {
            foreach (var name in key.GetValueNames())
            {
                if (name.Length == 0 || SkippedValues.Contains(name)) continue;
                var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
                {
                    string s => Quote(s),
                    string[] { Length: 0 } => "@Invalid()",
                    string[] list => string.Join(", ", list.Select(Quote)),
                    byte[] bytes => Quote(Encoding.Unicode.GetString(bytes)),
                    int number => number.ToString(CultureInfo.InvariantCulture),
                    long number => number.ToString(CultureInfo.InvariantCulture),
                    _ => null
                };
                if (value is not null) output.Append(prefix).Append(EscapeKey(name)).Append('=').Append(value).Append('\n');
            }
        }
        void Children(RegistryKey key, string prefix, StringBuilder output)
        {
            Values(key, prefix, output);
            foreach (var name in key.GetSubKeyNames().Where(n => !SkippedKeys.Contains(n)))
            {
                using var child = key.OpenSubKey(name);
                if (child is not null) Children(child, prefix + EscapeKey(name) + "\\", output);
            }
        }
        var general = new StringBuilder();
        Values(root, "", general);
        sections.Add(("General", general));
        foreach (var name in root.GetSubKeyNames().Where(n => !SkippedKeys.Contains(n)))
        {
            using var child = root.OpenSubKey(name);
            if (child is null) continue;
            var text = new StringBuilder();
            Children(child, "", text);
            sections.Add((EscapeKey(name), text));
        }
        return string.Join('\n', sections.Where(s => s.Text.Length > 0).Select(s => $"[{s.Name}]\n{s.Text}"));
    }

    internal static string EscapeKey(string name)
    {
        var output = new StringBuilder();
        foreach (var c in name.Replace('/', '\\')) // The registry backend stores a literal backslash as a slash.
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') output.Append(c);
            else output.Append(c <= 0xff ? $"%{(int)c:X2}" : $"%U{(int)c:X4}");
        return output.ToString();
    }

    internal static string Quote(string value)
    {
        var output = new StringBuilder("\"");
        var afterHex = false;
        foreach (var c in value)
        {
            // A hex escape consumes every following hex digit, so such a digit must be escaped too.
            var hex = c is < ' ' or > '~' || afterHex && char.IsAsciiHexDigit(c);
            if (hex) output.Append($"\\x{(int)c:x}");
            else if (c is '"' or '\\') output.Append('\\').Append(c);
            else output.Append(c);
            afterHex = hex;
        }
        return output.Append('"').ToString();
    }
}
