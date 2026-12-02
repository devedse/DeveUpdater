using System.Text;
using System.Text.RegularExpressions;

namespace DeveUpdater.Core.Index;

/// <summary>
/// Which files of a folder are not part of a build: the app's <c>.dupignore</c>, written like a <c>.gitignore</c>.
/// Ignored files are left out of the build (uploads and incoming/ alike) and left alone on players' PCs (never
/// deleted, never repaired), because the game itself writes them.
/// </summary>
/// <remarks>
/// <code>
/// # comments and empty lines are skipped
/// Saved/                  a folder called Saved, anywhere (trailing / = a folder)
/// *.log                   files ending in .log, anywhere (* stays within a folder)
/// /Lowbeam/Saved/Logs/    anchored: a leading / (or a / in the middle) counts from the top of the build
/// **/Crashes/             ** spans any number of folders
/// !Saved/keep-this.ini    ! makes an exception (the last matching line decides)
/// </code>
/// <para>A line that matches a folder ignores everything in it. Matching ignores upper and lower case (builds are
/// usually made on Windows).</para>
/// </remarks>
public sealed class IgnoreList
{
    private readonly List<(Regex Pattern, bool Negate, bool FolderOnly)> _rules = [];

    private IgnoreList(string text)
    {
        Text = text;
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            bool negate = line.StartsWith('!');
            if (negate)
            {
                line = line[1..].Trim();
            }

            line = line.Replace('\\', '/');
            bool folderOnly = line.EndsWith('/'), leadingSlash = line.StartsWith('/');
            line = line.Trim('/');
            if (line.Length == 0)
            {
                continue;
            }

            // Anchored to the top when it starts with / or has a / in the middle; otherwise it matches at any depth.
            bool anchored = leadingSlash || line.Contains('/');
            string body = Translate(line);
            _rules.Add((new Regex((anchored ? "^" : "^(?:.*/)?") + body + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), negate, folderOnly));
        }
    }

    /// <summary>The list as written.</summary>
    public string Text { get; }

    /// <summary>The number of rules (lines that are not empty or comments).</summary>
    public int Count => _rules.Count;

    /// <summary>A list that ignores nothing.</summary>
    public static IgnoreList Empty { get; } = new(string.Empty);

    public static IgnoreList Parse(string? text) => string.IsNullOrWhiteSpace(text) ? Empty : new IgnoreList(text);

    /// <summary>The list in <paramref name="path"/>; empty when there is no such file.</summary>
    public static IgnoreList Load(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : Empty;
        }
        catch (IOException)
        {
            return Empty;
        }
    }

    /// <summary>Whether the file at build path <paramref name="path"/> ("Lowbeam/Saved/Logs/x.log") is ignored.</summary>
    public bool IsIgnored(string path)
    {
        if (_rules.Count == 0)
        {
            return false;
        }

        // The file itself, and every folder it is in: "a/b/c.txt" → "a", "a/b" (folders) and "a/b/c.txt" (the file).
        var segments = path.Split('/');
        var candidates = new List<(string Path, bool IsFolder)>(segments.Length);
        var sb = new StringBuilder();
        for (int i = 0; i < segments.Length; i++)
        {
            if (i > 0)
            {
                sb.Append('/');
            }

            sb.Append(segments[i]);
            candidates.Add((sb.ToString(), i < segments.Length - 1));
        }

        bool ignored = false;
        foreach (var (pattern, negate, folderOnly) in _rules)
        {
            if (candidates.Any(c => (c.IsFolder || !folderOnly) && pattern.IsMatch(c.Path)))
            {
                ignored = !negate;
            }
        }

        return ignored;
    }

    /// <summary>A glob as a regular expression: ** any folders, * and ? within one folder name.</summary>
    private static string Translate(string glob)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                bool slashAfter = i + 2 < glob.Length && glob[i + 2] == '/';
                sb.Append(slashAfter ? "(?:.*/)?" : ".*");
                i += slashAfter ? 2 : 1;
            }
            else if (c == '*')
            {
                sb.Append("[^/]*");
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        return sb.ToString();
    }
}
