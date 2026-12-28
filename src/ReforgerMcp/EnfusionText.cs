using System.Text.RegularExpressions;

namespace ReforgerMcp;

// One block or property of a prefab, config or layout. Origin is the position in the inheritance chain.
public sealed class EnfusionNode
{
    public required string Head { get; init; }
    public string? Parent { get; init; }
    public int Line { get; init; }
    public int Origin { get; set; }
    public bool Block { get; init; }
    public bool Append { get; init; }
    public List<EnfusionNode> Children { get; init; } = [];
}

public static partial class EnfusionText
{
    [GeneratedRegex("\"?\\{([0-9A-Fa-f]{16})\\}([^\"]*)\"?")]
    public static partial Regex Reference();
    [GeneratedRegex("^(?<head>.*?)\\s*:\\s*\"(?<parent>\\{[0-9A-Fa-f]{16}\\}[^\"]*)\"$")]
    private static partial Regex Inherits();
    [GeneratedRegex("\"\\{([0-9A-Fa-f]{16})\\}\"")]
    private static partial Regex Instance();

    public static EnfusionNode Parse(string text)
    {
        var root = new EnfusionNode { Head = "", Block = true };
        var open = new Stack<EnfusionNode>([root]);
        int number = 1, start = 1;
        var pending = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i <= text.Length; i++)
        {
            char c = i < text.Length ? text[i] : '\n';
            if (c == '"') quoted = !quoted;
            if (c is not ('\n' or '{' or '}') || quoted && c != '\n')
            {
                if (pending.Length > 0 || !char.IsWhiteSpace(c)) { if (pending.Length == 0) start = number; pending.Append(c); }
                continue;
            }
            // Blocks usually span lines, but layouts also write short ones as `Name { value }`.
            quoted = false;
            var head = pending.ToString().TrimEnd();
            pending.Clear();
            if (c == '{')
            {
                bool append = head.EndsWith('+');
                if (append) head = head[..^1].TrimEnd();
                var parent = Inherits().Match(head);
                var node = new EnfusionNode { Head = parent.Success ? parent.Groups["head"].Value : head, Block = true, Append = append,
                    Line = head.Length == 0 ? number : start, Parent = parent.Success ? parent.Groups["parent"].Value : null };
                open.Peek().Children.Add(node);
                open.Push(node);
                continue;
            }
            if (head.Length > 0) open.Peek().Children.Add(new() { Head = head, Line = start });
            if (c == '\n') number++;
            else if (open.Count == 1) throw new InvalidDataException("Unexpected closing brace at line " + number + ".");
            else open.Pop();
        }
        if (open.Count != 1) throw new InvalidDataException("Missing closing brace for the block at line " + open.Peek().Line + ".");
        return root;
    }

    // Instances match by their GUID, other blocks and properties by their name.
    private static string Key(EnfusionNode node)
    {
        if (node.Block) return Instance().Match(node.Head) is { Success: true } id ? id.Groups[1].Value : node.Head;
        var head = node.Head;
        var end = head[0] == '"' ? head.IndexOf('"', 1) + 1 : head.IndexOf(' ');
        return end <= 0 ? head : head[..end];
    }
    private static bool Values(EnfusionNode node) => node.Children.All(c => !c.Block);
    // `components {` or `Slots {`: a plain word holding instances. A list of plain values is replaced as a whole.
    private static bool List(EnfusionNode node) => node.Block && !node.Head.Contains(' ') && Values(node);

    public static void Merge(EnfusionNode target, EnfusionNode child)
    {
        var known = new Dictionary<string, int>();
        for (int i = 0; i < target.Children.Count; i++) known.TryAdd(Key(target.Children[i]), i);
        foreach (var node in child.Children)
        {
            if (!known.TryGetValue(Key(node), out var index)) { known[Key(node)] = target.Children.Count; target.Children.Add(node); continue; }
            var existing = target.Children[index];
            if (!node.Block || !existing.Block) target.Children[index] = node;
            else if (node.Append) existing.Children.AddRange(node.Children);
            else if (List(node) && List(existing) && node.Children.Count > 0) target.Children[index] = node;
            else Merge(existing, node);
        }
    }

    public static void Mark(EnfusionNode node, int origin) { node.Origin = origin; foreach (var c in node.Children) Mark(c, origin); }

    // Origins are written only where they change, as "«1" for the first parent and "«0" for the resource itself.
    public static IEnumerable<string> Print(EnfusionNode node, int depth, int context, int maximum)
    {
        var mark = node.Origin == context ? "" : " «" + node.Origin;
        var indent = new string(' ', depth);
        var folded = depth > maximum && node.Children.Count > 0;
        yield return indent + node.Head + (node.Parent is null ? "" : " : \"" + node.Parent + "\"") + (folded ? " { … }" : node.Block ? " {" : "") + mark;
        if (!node.Block || folded) yield break;
        foreach (var child in node.Children) foreach (var line in Print(child, depth + 1, node.Origin, maximum)) yield return line;
        yield return indent + "}";
    }
}
