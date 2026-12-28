using System.Text;
using System.Text.RegularExpressions;

namespace Fulow.Application.GitSync;

/// <summary>
/// Reads and writes the Fulow files of a working directory, under the sync folder.
/// </summary>
/// <remarks>
/// Works with regular files and folders only: a symbolic link anywhere between the working directory and a file stops
/// the operation, so everything read, written or deleted is part of the repository.
/// </remarks>
public static partial class GitOpsWorkspace
{
    private static readonly string[] _folders = [GitOpsFormat.JobsFolder, GitOpsFormat.WorkflowsFolder, GitOpsFormat.CalendarsFolder];

    /// <summary>
    /// The sync folder as stored: forward slashes, no leading or trailing slash, empty for the root.
    /// </summary>
    /// <exception cref="ArgumentException">It leaves the repository (<c>..</c>), names the .git folder or uses other characters.</exception>
    public static string NormalizeFolder(string folder)
    {
        var text = (folder ?? string.Empty).Replace('\\', '/').Trim().Trim('/');

        if (text.Length == 0)
            return string.Empty;

        var segments = text.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Any(s => s is "." or ".." || s.Equals(".git", StringComparison.OrdinalIgnoreCase)) || !FolderPattern().IsMatch(text))
            throw new ArgumentException("The folder is a path inside the repository: letters, digits, '.', '_', '-' and '/', without '..' or '.git'.");

        return string.Join('/', segments);
    }

    /// <summary>
    /// The Fulow files under the sync folder, with paths relative to it.
    /// </summary>
    /// <exception cref="GitOperationException">A folder or file is a symbolic link.</exception>
    public static List<GitOpsFile> ReadFiles(string workingDirectory, string folder)
    {
        var root = Root(workingDirectory, folder);
        var files = new List<GitOpsFile>();

        foreach (var sub in _folders)
        {
            var directory = Path.Combine(root, sub);

            EnsureNoLinks(workingDirectory, directory);

            if (!Directory.Exists(directory))
                continue;

            foreach (var file in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
            {
                EnsureNoLinks(workingDirectory, file);

                var info = new FileInfo(file);

                if (info.Length > GitOpsFormat.MaxFileBytes)
                {
                    files.Add(new GitOpsFile($"{sub}/{info.Name}", new string(' ', GitOpsFormat.MaxFileBytes + 1)));
                    continue;
                }

                files.Add(new GitOpsFile($"{sub}/{info.Name}", File.ReadAllText(file, Encoding.UTF8)));
            }
        }

        return files;
    }

    /// <summary>
    /// Replaces the Fulow files under the sync folder with <paramref name="files"/>. Other files of the repository stay.
    /// </summary>
    /// <exception cref="GitOperationException">A folder or file is a symbolic link.</exception>
    public static void WriteFiles(string workingDirectory, string folder, IEnumerable<GitOpsFile> files)
    {
        var root = Root(workingDirectory, folder);

        foreach (var sub in _folders)
        {
            var directory = Path.Combine(root, sub);

            EnsureNoLinks(workingDirectory, directory);

            if (!Directory.Exists(directory))
                continue;

            foreach (var file in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
            {
                EnsureNoLinks(workingDirectory, file);
                File.Delete(file);
            }
        }

        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;

        foreach (var file in files)
        {
            var target = Path.GetFullPath(Path.Combine(root, file.Path));

            if (!target.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidOperationException($"'{file.Path}' is outside the sync folder.");

            EnsureNoLinks(workingDirectory, target);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, file.Content, new UTF8Encoding(false));
        }
    }

    private static string Root(string workingDirectory, string folder)
    {
        var normalized = NormalizeFolder(folder);

        return normalized.Length == 0 ? workingDirectory : Path.Combine(workingDirectory, normalized.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>
    /// Checks every folder between the working directory and <paramref name="path"/>, and the path itself. Links whose
    /// target is missing count too.
    /// </summary>
    private static void EnsureNoLinks(string workingDirectory, string path)
    {
        var start = Path.GetFullPath(workingDirectory);
        var current = start;

        foreach (var segment in Path.GetRelativePath(start, Path.GetFullPath(path)).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);

            if (new FileInfo(current).LinkTarget != null)
                throw new GitOperationException($"'{Path.GetRelativePath(start, current).Replace(Path.DirectorySeparatorChar, '/')}' in the repository is a symbolic link. Git sync works with regular files and folders only: replace the link and try again.");
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9._/-]{1,300}$")]
    private static partial Regex FolderPattern();
}
