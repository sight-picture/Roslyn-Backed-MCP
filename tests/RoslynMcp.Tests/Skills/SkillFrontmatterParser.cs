using System.Text.RegularExpressions;

namespace RoslynMcp.Tests.Skills;

internal static class SkillFrontmatterParser
{
    private static readonly Regex FrontmatterPattern =
        new(@"^---\s*\r?\n(?<body>.*?)\r?\n---\s*\r?\n", RegexOptions.Compiled | RegexOptions.Singleline);

    internal static Dictionary<string, string>? TryExtract(string contents)
    {
        var match = FrontmatterPattern.Match(contents);
        if (!match.Success)
        {
            return null;
        }

        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in match.Groups["body"].Value.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }

            dict[key] = value;
        }

        return dict;
    }

    internal static Dictionary<string, string> Extract(string contents, string path)
    {
        var frontmatter = TryExtract(contents);
        Assert.IsTrue(
            frontmatter is not null,
            $"{path} is missing a '---'-delimited frontmatter block at the file head.");
        return frontmatter!;
    }
}
