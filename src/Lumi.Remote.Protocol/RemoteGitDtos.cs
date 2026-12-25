namespace Lumi.Remote.Protocol;

/// <summary>Read-only inspection of one chat's repository, never the desktop's selected chat.</summary>
public sealed class RemoteGitChanges
{
    public Guid ChatId { get; set; }
    public Guid? ProjectId { get; set; }
    public string ScopeLabel { get; set; } = "";
    public string ScopeId { get; set; } = "";
    public bool UsesWorktree { get; set; }
    public bool IsRepository { get; set; }
    public bool IsTruncated { get; set; }
    public string? Message { get; set; }

    /// <summary>The repository's folder and its branch. Null from a PC that doesn't tell them.</summary>
    public string? Root { get; set; }
    public string? Branch { get; set; }
    public List<RemoteGitFile> Files { get; set; } = [];
}

public sealed class RemoteGitFile
{
    public string Path { get; set; } = "";
    public string Status { get; set; } = "";
    public string Kind { get; set; } = "";
    public int? LinesAdded { get; set; }
    public int? LinesRemoved { get; set; }
    public bool IsBinary { get; set; }

    /// <summary>The submodule the file is in, or whose commit moved, by its path. Null in the repository itself.</summary>
    public string? Submodule { get; set; }
}

public sealed class RemoteGitDiff
{
    public Guid ChatId { get; set; }
    public string ScopeId { get; set; } = "";
    public string Path { get; set; } = "";
    public string UnifiedDiff { get; set; } = "";
    public string? Message { get; set; }
    public bool IsTruncated { get; set; }
    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
}
