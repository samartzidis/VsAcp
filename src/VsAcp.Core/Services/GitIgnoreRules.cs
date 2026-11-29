using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VsAcp.Core.Configuration;

namespace VsAcp.Core.Services;

/// <summary>
/// The project's own ignore rules (every <c>.gitignore</c>, <c>.git/info/exclude</c> and the user's global excludes,
/// exactly as git applies them), read through the project's git repository. Used to keep ignored files (build output,
/// generated code) out of the pending list's "Other changes"; checkpoints still capture them.
/// <para>
/// Read-only: the repository is opened only to ask libgit2 whether a path is ignored, never written. A workspace that
/// is not in a git repository has no rules, so nothing is ignored.
/// </para>
/// </summary>
public sealed class GitIgnoreRules
{
    readonly string _workspaceFolder;
    readonly ILogger<GitIgnoreRules> _logger;
    readonly Lazy<string?> _repositoryPath;

    public GitIgnoreRules(IOptions<VsAcpOptions> options, ILogger<GitIgnoreRules> logger)
    {
        _workspaceFolder = options.Value.WorkingDirectory;
        _logger = logger;
        _repositoryPath = new Lazy<string?>(Discover);
    }

    string? Discover()
    {
        try
        {
            var found = Repository.Discover(_workspaceFolder);
            _logger.LogInformation("[GitIgnore] {Result}", found is null ? $"No git repository holds {_workspaceFolder}; no ignore rules" : $"Ignore rules from {found}");
            return found;
        }
        catch (Exception ex)
        {
            _logger.LogInformation("[GitIgnore] Could not look for a git repository ({Msg}); no ignore rules", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Which of <paramref name="absolutePaths"/> (files) the project's git ignores. Opens the repository once for all
    /// of them. Empty when there is no repository or it cannot be read.
    /// </summary>
    public IReadOnlyCollection<string> IgnoredAmong(IEnumerable<string> absolutePaths)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var repositoryPath = _repositoryPath.Value;
        if (repositoryPath is null) return ignored;
        try
        {
            using var repo = new Repository(repositoryPath);
            var workDir = repo.Info.WorkingDirectory;
            if (workDir is null) return ignored;
            var root = Path.GetFullPath(workDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            foreach (var path in absolutePaths)
            {
                var full = Path.GetFullPath(path);
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                var relative = full.Substring(root.Length).Replace('\\', '/');
                if (relative.Length > 0 && repo.Ignore.IsPathIgnored(relative)) ignored.Add(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("[GitIgnore] Could not read the ignore rules: {Msg}", ex.Message);
        }
        return ignored;
    }
}
