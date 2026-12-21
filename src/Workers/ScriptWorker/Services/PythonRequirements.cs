using Milvasoft.Fulow.Sdk.Worker.Exceptions;
using System.Text;
using System.Text.RegularExpressions;

namespace ScriptWorker.Services;

/// <summary>
/// Reads the Python packages a job asks for: a requirements.txt text and a PEP 723 <c># /// script</c> block in the code.
/// Everything that could change where packages come from (option lines such as <c>--index-url</c>, <c>-e</c>,
/// <c>-r</c>) is refused, so the worker's index stays the only one.
/// </summary>
public static partial class PythonRequirements
{
    private const int _maxLineLength = 8192;

    // The block of PEP 723: "# /// script", lines starting with "#", "# ///".
    [GeneratedRegex(@"^# /// (?<type>[a-zA-Z0-9-]+)[ \t]*\n(?<content>(?:^#(?:| .*)\n)*)^# ///[ \t]*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex MetadataBlockRegex();

    [GeneratedRegex(@"^\s*dependencies\s*=", RegexOptions.CultureInvariant)]
    private static partial Regex DependenciesKeyRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    /// <summary>
    /// The <c>dependencies</c> of the PEP 723 <c>script</c> block of <paramref name="code"/>; empty when there is none.
    /// </summary>
    public static List<string> ParseInlineMetadata(string code)
    {
        if (string.IsNullOrEmpty(code) || !code.Contains("# /// script", StringComparison.Ordinal))
            return [];

        // As in PEP 723, the last line "# ///" of the comment block closes it.
        var text = code.Replace("\r\n", "\n");

        if (!text.EndsWith('\n'))
            text += "\n";

        if (text.Split('\n').Count(l => l.TrimEnd() == "# /// script") > 1)
            throw new PermanentJobException("The code has more than one '# /// script' block; PEP 723 allows one.");

        var blocks = MetadataBlockRegex().Matches(text).Where(m => m.Groups["type"].Value == "script").ToList();

        if (blocks.Count == 0)
            throw new PermanentJobException("The code has a '# /// script' line but no closing '# ///' line; see PEP 723.");

        if (blocks.Count > 1)
            throw new PermanentJobException("The code has more than one '# /// script' block; PEP 723 allows one.");

        var toml = new StringBuilder();

        foreach (var line in blocks[0].Groups["content"].Value.Split('\n'))
        {
            if (line.Length == 0)
                continue;

            toml.Append(line.Length > 1 ? line[2..] : string.Empty).Append('\n');
        }

        var dependencies = ReadDependenciesArray(toml.ToString());

        foreach (var dependency in dependencies)
            ValidateSpec(dependency, "The '# /// script' block names");

        return dependencies;
    }

    /// <summary>
    /// The requirements of a requirements.txt text, one per item, with comments and blank lines removed and continued
    /// lines joined. Refuses option lines and options other than <c>--hash</c>.
    /// </summary>
    public static List<string> ParseRequirementsText(string text)
    {
        var requirements = new List<string>();

        if (string.IsNullOrWhiteSpace(text))
            return requirements;

        var logical = new StringBuilder();

        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            // A line ending in a backslash goes on in the next one.
            if (raw.EndsWith('\\'))
            {
                logical.Append(raw[..^1]).Append(' ');
                continue;
            }

            logical.Append(raw);
            var line = StripComment(logical.ToString()).Trim();
            logical.Clear();

            if (line.Length == 0)
                continue;

            if (line.Length > _maxLineLength)
                throw new PermanentJobException($"A requirement line is longer than {_maxLineLength} characters.");

            if (line.StartsWith('-'))
                throw new PermanentJobException($"Requirement line '{Shorten(line)}' is an option. Options such as --index-url, -r or -e are not allowed; the worker's package index is used.");

            foreach (var token in WhitespaceRegex().Split(line).Skip(1))
            {
                if (token.StartsWith('-') && !token.StartsWith("--hash=", StringComparison.Ordinal) && !token.StartsWith("--hash:", StringComparison.Ordinal))
                    throw new PermanentJobException($"Requirement line '{Shorten(line)}' has the option '{token}'. Only --hash=... is allowed after a requirement.");
            }

            ValidateSpec(line, "Requirements name");
            requirements.Add(line);
        }

        return requirements;
    }

    /// <summary>
    /// Refuses a requirement that could be read as an option or holds control characters.
    /// </summary>
    public static void ValidateSpec(string spec, string source)
    {
        if (string.IsNullOrWhiteSpace(spec))
            throw new PermanentJobException($"{source} an empty requirement.");

        if (spec.TrimStart().StartsWith('-'))
            throw new PermanentJobException($"{source} '{Shorten(spec)}', which starts with '-' and could be read as an option.");

        if (spec.Any(char.IsControl))
            throw new PermanentJobException($"{source} a requirement with a control character or line break.");
    }

    /// <summary>
    /// Text of a requirements file holding <paramref name="requirements"/>, one per line.
    /// </summary>
    public static string ToRequirementsFile(IEnumerable<string> requirements) => string.Concat(requirements.Select(r => r + "\n"));

    private static string StripComment(string line)
    {
        // pip reads "#" as a comment at the start of a line or after whitespace; "pkg#egg" is not a comment.
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                return line[..i];
        }

        return line;
    }

    private static string Shorten(string value) => value.Length > 80 ? value[..80] + "..." : value;

    /// <summary>
    /// Reads the top-level <c>dependencies = [ "...", '...' ]</c> array of a TOML document. Only what PEP 723 needs:
    /// the array of strings, across lines, with comments and a trailing comma.
    /// </summary>
    private static List<string> ReadDependenciesArray(string toml)
    {
        var lines = toml.Split('\n');
        var offset = 0;

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();

            // Keys after a table header belong to that table, such as [tool.uv].
            if (trimmed.StartsWith('['))
                break;

            if (DependenciesKeyRegex().IsMatch(line))
                return ReadStringArray(toml, offset + line.IndexOf('=') + 1);

            offset += line.Length + 1;
        }

        return [];
    }

    private static List<string> ReadStringArray(string text, int position)
    {
        var items = new List<string>();
        var i = SkipBlank(text, position);

        if (i >= text.Length || text[i] != '[')
            throw new PermanentJobException("'dependencies' in the '# /// script' block must be an array of strings.");

        i++;

        while (true)
        {
            i = SkipBlank(text, i);

            if (i >= text.Length)
                throw new PermanentJobException("The 'dependencies' array of the '# /// script' block is not closed with ']'.");

            var c = text[i];

            if (c == ']')
                return items;

            if (c == ',')
            {
                i++;
                continue;
            }

            if (c is not ('"' or '\''))
                throw new PermanentJobException("'dependencies' in the '# /// script' block must hold only quoted strings.");

            var value = new StringBuilder();
            var literal = c == '\'';
            i++;

            while (true)
            {
                if (i >= text.Length || text[i] == '\n')
                    throw new PermanentJobException("A string in the 'dependencies' of the '# /// script' block is not closed.");

                var ch = text[i];

                if (ch == c)
                {
                    i++;
                    break;
                }

                if (!literal && ch == '\\' && i + 1 < text.Length)
                {
                    var next = text[i + 1];
                    value.Append(next switch { 'n' => '\n', 't' => '\t', 'r' => '\r', _ => next });
                    i += 2;
                    continue;
                }

                value.Append(ch);
                i++;
            }

            items.Add(value.ToString().Trim());
        }
    }

    private static int SkipBlank(string text, int i)
    {
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
            }
            else if (text[i] == '#')
            {
                while (i < text.Length && text[i] != '\n')
                    i++;
            }
            else
            {
                break;
            }
        }

        return i;
    }
}
