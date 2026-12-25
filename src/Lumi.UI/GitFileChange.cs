using Lumi.UI;

namespace Lumi.Services;

public enum GitChangeKind { Modified, Added, Deleted, Renamed, Untracked, Submodule }

/// <summary>A changed file, however it was found: by git here, or by another computer.</summary>
public class GitFileChange
{
    /// <summary>Path relative to the outermost repository the change was collected from. For files
    /// inside a submodule this includes the submodule prefix (e.g. <c>Strata/src/Foo.cs</c>).</summary>
    public required string RelativePath { get; init; }
    public required string FullPath { get; init; }
    public required GitChangeKind Kind { get; init; }
    public required string StatusCode { get; init; }

    /// <summary>Root of the git repository that actually owns this change — the submodule root for
    /// submodule files, otherwise the outer repository root. Use this as the working directory for
    /// per-file git commands.</summary>
    public required string RepoRoot { get; init; }

    /// <summary>Path relative to <see cref="RepoRoot"/> (no submodule prefix).</summary>
    public required string RepoRelativePath { get; init; }

    /// <summary>Source path of a rename/copy, relative to <see cref="RepoRoot"/>. Like
    /// <see cref="RepoRelativePath"/>, this never includes the outer submodule prefix.</summary>
    public string? OriginalRepoRelativePath { get; init; }

    /// <summary>Repo-relative path of the submodule that owns this change, or null for the outer
    /// repository. Nested submodules are joined with '/'.</summary>
    public string? SubmodulePath { get; init; }

    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
    public bool HasLineStatistics { get; set; }
    public bool IsBinary { get; set; }

    /// <summary>What its kind leaves out, such as a conflict. Shown after its name.</summary>
    public string? Note { get; init; }

    public bool IsSubmoduleFile => !string.IsNullOrEmpty(SubmodulePath);

    /// <summary>Display name of the owning submodule (last path segment), or null.</summary>
    public string? SubmoduleName => string.IsNullOrEmpty(SubmodulePath)
        ? null
        : SubmodulePath[(SubmodulePath.LastIndexOf('/') + 1)..];

    public string FileName => Kind == GitChangeKind.Submodule
        ? RelativePath[(RelativePath.LastIndexOf('/') + 1)..]
        : Path.GetFileName(RelativePath);

    public string? Directory => Path.GetDirectoryName(RelativePath)?.Replace('\\', '/');

    /// <summary>Directory of this change relative to its own repository (no submodule prefix).</summary>
    public string? RepoRelativeDirectory => Path.GetDirectoryName(RepoRelativePath)?.Replace('\\', '/');

    public string KindIcon => Kind switch
    {
        GitChangeKind.Modified => "M",
        GitChangeKind.Added => "A",
        GitChangeKind.Deleted => "D",
        GitChangeKind.Renamed => "R",
        GitChangeKind.Untracked => "U",
        GitChangeKind.Submodule => "S",
        _ => "?"
    };

    public string KindLabel => Kind switch
    {
        GitChangeKind.Modified => "Modified",
        GitChangeKind.Added => "Added",
        GitChangeKind.Deleted => "Deleted",
        GitChangeKind.Renamed => "Renamed",
        GitChangeKind.Untracked => "Untracked",
        GitChangeKind.Submodule => "Submodule",
        _ => "Unknown"
    };

    public string DisplayKindLabel => Kind switch
    {
        GitChangeKind.Modified => UIText.Lookup("Git_FileKindModified"),
        GitChangeKind.Added => UIText.Lookup("Git_FileKindAdded"),
        GitChangeKind.Deleted => UIText.Lookup("Git_FileKindDeleted"),
        GitChangeKind.Renamed => UIText.Lookup("Git_FileKindRenamed"),
        GitChangeKind.Untracked => UIText.Lookup("Git_FileKindUntracked"),
        GitChangeKind.Submodule => UIText.Lookup("Git_FileKindSubmodule"),
        _ => UIText.Lookup("Git_FileKindUnknown")
    };

    /// <summary>Reprojects a change collected inside a submodule so it reads relative to the parent
    /// repository, while keeping the owning repo root for per-file git commands.</summary>
    internal GitFileChange WithSubmodulePrefix(string submodulePath)
    {
        var prefix = submodulePath.Replace('\\', '/').Trim('/');
        return new GitFileChange
        {
            RelativePath = $"{prefix}/{RelativePath}",
            FullPath = FullPath,
            Kind = Kind,
            StatusCode = StatusCode,
            RepoRoot = RepoRoot,
            RepoRelativePath = RepoRelativePath,
            OriginalRepoRelativePath = OriginalRepoRelativePath,
            SubmodulePath = string.IsNullOrEmpty(SubmodulePath) ? prefix : $"{prefix}/{SubmodulePath}",
            LinesAdded = LinesAdded,
            LinesRemoved = LinesRemoved,
            HasLineStatistics = HasLineStatistics,
            IsBinary = IsBinary,
        };
    }

    /// <summary>Turns the opaque "submodule is dirty" entry into an explicit commit-pointer row that
    /// groups with the rest of that submodule's changes.</summary>
    internal GitFileChange AsSubmodulePointer() => new()
    {
        RelativePath = RelativePath,
        FullPath = FullPath,
        Kind = GitChangeKind.Submodule,
        StatusCode = StatusCode,
        RepoRoot = RepoRoot,
        RepoRelativePath = RepoRelativePath,
        OriginalRepoRelativePath = OriginalRepoRelativePath,
        SubmodulePath = RepoRelativePath.Replace('\\', '/').Trim('/'),
    };
}
