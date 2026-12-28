using System.Text;
using System.Text.RegularExpressions;

namespace ReforgerMcp;

public sealed record ScriptMember(int Line, string Signature, string? Doc);
public sealed record ScriptType(string Name, string Header, string? Base, bool Modded, int Line, ScriptMember[] Members)
{
    public string EntryId { get; init; } = "";
}

// Reads declarations out of Enforce source: types, bases and member signatures. It does not evaluate
// code. Only the first branch of a preprocessor condition is read, which keeps braces balanced.
public static partial class ScriptParser
{
    [GeneratedRegex(@"^(?:(?:modded|sealed|abstract|partial)\s+)*(class|enum)\s+(\w+)\s*(?:<[^{]*?>)?\s*(?:(?::|\bextends\b)\s*(\w+))?", RegexOptions.CultureInvariant)]
    private static partial Regex Header();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    public static List<ScriptType> Parse(string text)
    {
        var types = new List<ScriptType>();
        var members = new List<ScriptMember>();
        var statement = new StringBuilder();
        var attributes = new List<string>();
        (string Name, string Header, string? Base, bool Modded, bool Enum, int Line)? current = null;
        int depth = 0, parens = 0, line = 1, start = 0, conditions = 0;
        bool initializer = false, lineStart = true;
        string? doc = null;

        void Clear() { statement.Clear(); attributes.Clear(); doc = null; start = 0; parens = 0; initializer = false; }
        string Statement() => Space().Replace(statement.ToString(), " ").Trim();
        void Member()
        {
            var signature = Statement();
            if (signature.Length > 0)
            {
                if (signature.Length > 400) signature = signature[..400] + "…";
                members.Add(new(start, (attributes.Count > 0 ? "[" + string.Join(", ", attributes) + "] " : "") + signature, doc));
            }
            Clear();
        }
        void Append(char c) { if (start == 0 && !char.IsWhiteSpace(c)) start = line; if (start != 0) statement.Append(c); }
        int Quoted(int from)
        {
            var end = from + 1;
            while (end < text.Length && text[end] != text[from] && text[end] != '\n') end += text[end] == '\\' ? 2 : 1;
            return Math.Min(end, text.Length - 1);
        }

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i], next = i + 1 < text.Length ? text[i + 1] : '\0';
            bool collecting = depth <= 1 || initializer;
            if (c == '\n') { line++; lineStart = true; if (collecting) Append(' '); continue; }
            if (char.IsWhiteSpace(c)) { if (collecting) Append(' '); continue; }
            if (c == '/' && next == '/')
            {
                var end = text.IndexOf('\n', i); if (end < 0) end = text.Length;
                if (depth <= 1 && start == 0 && i + 2 < text.Length && text[i + 2] == '!') Document(text[(i + 3)..end]);
                i = end - 1; continue;
            }
            if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal); if (end < 0) end = text.Length;
                if (depth <= 1 && start == 0 && i + 2 < end && text[i + 2] is '!' or '*') { doc = null; Document(text[Math.Min(i + 3, end)..end]); }
                line += text.AsSpan(i, end - i).Count('\n');
                i = Math.Min(end + 1, text.Length); continue;
            }
            if (c == '#' && lineStart)
            {
                var end = text.IndexOf('\n', i); if (end < 0) end = text.Length;
                var directive = text.AsSpan(i + 1, end - i - 1).Trim();
                if (directive.StartsWith("if")) conditions++;
                else if (directive.StartsWith("endif")) conditions = Math.Max(0, conditions - 1);
                else if (directive.StartsWith("el") && conditions > 0)
                {
                    for (int nested = 0; end < text.Length;)
                    {
                        line++;
                        var from = end + 1; end = text.IndexOf('\n', from); if (end < 0) end = text.Length;
                        var skipped = text.AsSpan(from, end - from).Trim();
                        if (skipped.StartsWith("#if")) nested++;
                        else if (skipped.StartsWith("#endif") && nested-- == 0) { conditions--; break; }
                    }
                }
                i = end - 1; continue;
            }
            lineStart = false;
            if (c is '"' or '\'')
            {
                var end = Quoted(i);
                if (collecting) for (int k = i; k <= end; k++) Append(text[k]);
                i = end; continue;
            }
            if (c == '[' && collecting && start == 0)
            {
                var from = i + 1;
                for (int nested = 1; nested > 0 && ++i < text.Length;)
                {
                    if (text[i] is '"' or '\'') i = Quoted(i);
                    else if (text[i] == '\n') line++;
                    else if (text[i] == '[') nested++;
                    else if (text[i] == ']') nested--;
                }
                var name = new string(text.AsSpan(from, Math.Min(i, text.Length) - from).TrimStart().ToString().TakeWhile(x => char.IsLetterOrDigit(x) || x == '_').ToArray());
                if (depth == 1 && name.Length > 0) attributes.Add(name);
                continue;
            }
            if (c == '{')
            {
                if (depth == 0)
                {
                    var header = Statement();
                    var match = Header().Match(header);
                    if (match.Success)
                    {
                        current = (match.Groups[2].Value, header, match.Groups[3].Success ? match.Groups[3].Value : null,
                            header.StartsWith("modded ", StringComparison.Ordinal), match.Groups[1].Value == "enum", start);
                        members.Clear();
                    }
                    Clear();
                }
                else if (depth == 1 && !initializer)
                {
                    if (parens > 0 || TopLevelAssignment(statement)) { initializer = true; Append(c); }
                    else Member();
                }
                else if (initializer) Append(c);
                depth++; continue;
            }
            if (c == '}')
            {
                if (depth > 0) depth--;
                if (depth == 0)
                {
                    if (current is { } type)
                    {
                        if (type.Enum) Member();
                        types.Add(new(type.Name, type.Header, type.Base, type.Modded, type.Line, [.. members]));
                    }
                    current = null; Clear();
                }
                else if (initializer) Append(c);
                continue;
            }
            if (!collecting) continue;
            if (c == '(') parens++;
            else if (c == ')') parens--;
            if (c == ';' && depth <= 1) { if (depth == 1 && current is not null) Member(); else Clear(); continue; }
            if (c == ',' && depth == 1 && parens == 0 && current?.Enum == true) { Member(); continue; }
            Append(c);
        }
        return types;

        void Document(string comment)
        {
            var words = Space().Replace(comment.Replace("*", " "), " ").Trim();
            if (words.Length == 0) return;
            doc = doc is null ? words : doc + " " + words;
            if (doc.Length > 240) doc = doc[..240] + "…";
        }
    }

    private static bool TopLevelAssignment(StringBuilder statement)
    {
        for (int i = 0, nested = 0; i < statement.Length; i++)
            switch (statement[i])
            {
                case '(': nested++; break;
                case ')': nested--; break;
                case '=' when nested == 0: return true;
            }
        return false;
    }
}

// All script declarations of one catalogue revision.
public sealed class ScriptIndex
{
    private readonly Dictionary<string, ScriptType[]> types;
    private readonly ILookup<string, ScriptType> children;
    public ScriptIndex(IEnumerable<ScriptType> parsed, Func<string, int> rank)
    {
        // The archive with the most scripts holds the original; mods carry copies and modded classes.
        types = parsed.GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.OrderBy(t => t.Modded).ThenByDescending(t => rank(t.EntryId)).ToArray());
        children = types.Values.Where(t => !t[0].Modded && t[0].Base is not null).Select(t => t[0]).ToLookup(t => t.Base!);
    }
    public bool Has(string name) => types.ContainsKey(name);
    public int Count => types.Count;
    private static string At(ScriptType type) => type.EntryId + ":" + type.Line;

    private ScriptType[] Ancestors(ScriptType type)
    {
        var chain = new List<ScriptType>();
        var seen = new HashSet<string> { type.Name };
        for (var name = type.Base; name is not null && seen.Add(name) && types.TryGetValue(name, out var parents); name = parents[0].Base) chain.Add(parents[0]);
        return [.. chain];
    }

    private static string Show(ScriptMember member, bool docs) =>
        $"{member.Line}: {member.Signature}{(docs && member.Doc is not null ? " // " + member.Doc : "")}";

    public object Type(string name, string[] terms, int limit)
    {
        if (!types.TryGetValue(name, out var declarations))
            return new { name, error = "Not declared in the prepared scripts.", similar = Similar(name) };
        var main = declarations[0];
        var ancestors = Ancestors(main);
        var mods = declarations.Where(t => t.Modded).ToArray();
        var copies = declarations.Skip(1).Where(t => !t.Modded).ToArray();
        bool Wanted(ScriptMember m) => terms.All(t => m.Signature.Contains(t, StringComparison.OrdinalIgnoreCase));
        var remaining = limit;
        // Without a member filter only the type's own members are listed; with one, inherited and modded matches are too.
        var groups = new List<object>();
        int total = 0;
        foreach (var type in terms.Length == 0 ? [main] : new[] { main }.Concat(ancestors).Concat(mods))
        {
            var found = type.Members.Where(Wanted).ToArray();
            total += found.Length;
            if (found.Length == 0 || remaining == 0) continue;
            var shown = found.Take(remaining).ToArray();
            remaining -= shown.Length;
            groups.Add(new { declaredBy = type.Name, at = At(type), members = shown.Select(m => Show(m, terms.Length > 0)).ToArray() });
        }
        // A member question does not need the family lists again.
        if (terms.Length > 0) return new
        {
            name, declaration = main.Header, at = At(main), inherits = ancestors.Length == 0 ? null : ancestors.Select(t => t.Name).ToArray(),
            memberTotal = total, members = groups
        };
        var derived = children[name].Select(t => t.Name).Order(StringComparer.Ordinal).ToArray();
        return new
        {
            name, declaration = main.Header, at = At(main),
            inherits = ancestors.Length == 0 ? null : ancestors.Select(t => t.Name).ToArray(),
            unresolvedBase = (ancestors.LastOrDefault() ?? main).Base is { } missing && !types.ContainsKey(missing) ? missing : null,
            derived = derived.Length == 0 ? null : derived.Take(12).ToArray(), derivedTotal = derived.Length > 12 ? (int?)derived.Length : null,
            moddedIn = mods.Length == 0 ? null : mods.Take(6).Select(At).ToArray(), moddedTotal = mods.Length > 6 ? (int?)mods.Length : null,
            otherDeclarations = copies.Length == 0 ? null : copies.Take(3).Select(At).ToArray(),
            memberTotal = total, members = groups
        };
    }

    public object Members(string[] terms, int limit)
    {
        var hits = types.Values.SelectMany(t => t).Select(t => (Type: t, Found: t.Members.Where(m => terms.All(x =>
            m.Signature.Contains(x, StringComparison.OrdinalIgnoreCase))).ToArray())).Where(h => h.Found.Length > 0)
            // A declaration comes before its many overrides, originals before mods.
            .OrderBy(h => h.Type.Modded).ThenBy(h => h.Found.All(m => m.Signature.Contains("override ", StringComparison.Ordinal))).ThenBy(h => h.Type.Name, StringComparer.Ordinal).ToArray();
        var remaining = limit;
        var groups = new List<object>();
        foreach (var (type, found) in hits)
        {
            if (remaining == 0) break;
            var shown = found.Take(remaining).ToArray();
            remaining -= shown.Length;
            groups.Add(new { declaredBy = type.Name, at = At(type), members = shown.Select(m => Show(m, true)).ToArray() });
        }
        return new { memberTotal = hits.Sum(h => h.Found.Length), members = groups };
    }

    [ThreadStatic] private static int[]? row;
    public string[] Similar(string name)
    {
        int Distance(string other)
        {
            if (Math.Abs(other.Length - name.Length) > 4) return 99;
            var costs = row is { } r && r.Length > other.Length ? r : row = new int[Math.Max(128, other.Length + 1)];
            for (int j = 0; j <= other.Length; j++) costs[j] = j;
            for (int i = 1; i <= name.Length; i++)
            {
                int corner = costs[0]; costs[0] = i;
                for (int j = 1; j <= other.Length; j++)
                {
                    int above = costs[j];
                    costs[j] = Math.Min(Math.Min(above, costs[j - 1]) + 1, corner + (char.ToLowerInvariant(name[i - 1]) == char.ToLowerInvariant(other[j - 1]) ? 0 : 1));
                    corner = above;
                }
            }
            return costs[other.Length];
        }
        var bare = name.StartsWith("SCR_", StringComparison.OrdinalIgnoreCase) ? name[4..] : name;
        return types.Keys.Select(k => (Name: k, Score: k.Contains(bare, StringComparison.OrdinalIgnoreCase) ? (k.Length - bare.Length) / 8 : Distance(k)))
            .Where(k => k.Score <= Math.Max(3, name.Length / 4)).OrderBy(k => k.Score).ThenBy(k => k.Name.Length).Take(8).Select(k => k.Name).ToArray();
    }
}
