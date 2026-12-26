using System.Text.RegularExpressions;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Services.Acp;

/// <summary>
/// Copilot's runtime settles a permission request from its rules before it asks the host. An ACP agent only asks,
/// so this applies the same native rules, in the same order, to what it asks for and to the Lumi tools it calls.
/// </summary>
/// <param name="folder">The chat's folder, which a rule's file or folder can be given from.</param>
internal sealed class AcpApprovals(ManagedSettings? managed, string? folder)
{
    public enum Verdict { Host, Allow, Deny, Person }

    private PermissionRule[] _alwaysAsk = AskRules(managed);
    private readonly List<PermissionRule> _forSession = [];
    private PermissionRulesSet _rules = new() { Approved = [], Denied = [] };
    private bool _allowReads = true;

    private static PermissionRule[] AskRules(ManagedSettings? layer) => [.. (layer?.Permissions?.Ask ?? []).Select(ReadPattern)];
    public void SetAskLayer(ManagedSettings? layer) => _alwaysAsk = AskRules(layer);

    /// <summary>A rule says never or always ask, so nothing but these rules may settle a request first.</summary>
    public bool Restricts => _alwaysAsk.Length > 0 || _rules.Denied.Count > 0;

    /// <summary>Some agents need a startup setting to ask about reads and writes in temporary folders.</summary>
    public bool RestrictsFiles(bool includeWrites) => _alwaysAsk.Concat(_rules.Denied)
        .Any(rule => rule.Kind == "read" || includeWrites && rule.Kind == "write");

    /// <param name="allowReads">Reading needs no approval where no rule restricts it.</param>
    public void SetRules(PermissionRulesSet rules, bool allowReads = true) => (_rules, _allowReads) = (rules, allowReads);
    public void ForgetSession() => _forSession.Clear();

    /// <param name="call">The agent's report distinguishes a folder search from a single read and flags unclear calls.</param>
    public Verdict Check(PermissionRequest request, AcpToolCall? call = null)
    {
        bool MatchesRestriction(PermissionRule rule) =>
            Covers(rule, request, anywhere: true, search: call?.Name is "grep" or "glob");

        if (_rules.Denied.Any(MatchesRestriction))
            return Verdict.Deny;
        if (call?.Unclear is not null && Restricts || _alwaysAsk.Any(MatchesRestriction))
            return Verdict.Person;
        return request is PermissionRequestCustomTool { SkipPermission: true }
               || request is PermissionRequestRead or PermissionRequestMcp { ReadOnly: true } && _allowReads
               || _rules.Approved.Concat(_forSession).Any(rule => Covers(rule, request, anywhere: false))
            ? Verdict.Allow : Verdict.Host;
    }

    /// <summary>"Allow for this chat": later requests like this one don't ask again.</summary>
    public void Remember(PermissionDecisionApproveForSessionApproval? approval) => _forSession.AddRange(approval switch
    {
        PermissionDecisionApproveForSessionApprovalCommands commands =>
            commands.CommandIdentifiers.Select(static name => new PermissionRule { Kind = "shell", Argument = name + ":*" }),
        PermissionDecisionApproveForSessionApprovalWrite => [new PermissionRule { Kind = "write" }],
        PermissionDecisionApproveForSessionApprovalMcp mcp => [new PermissionRule { Kind = mcp.ServerName, Argument = mcp.ToolName }],
        PermissionDecisionApproveForSessionApprovalCustomTool tool => [new PermissionRule { Kind = "custom-tool", Argument = tool.ToolName }],
        _ => []
    });

    /// <param name="anywhere">
    /// A rule that restricts looks for its command anywhere in a line of them, and for its folder anywhere on the disk.
    /// One that allows covers only a command that stands alone, so "git push" never lets "git push &amp;&amp; rm -r ."
    /// through, and only that folder.
    /// </param>
    private bool Covers(PermissionRule rule, PermissionRequest request, bool anywhere, bool search = false) => request switch
    {
        PermissionRequestShell shell => rule.Kind == "shell" && (rule.Argument is not { } prefix
            || CoversCommand(prefix[..^(prefix.EndsWith(":*", StringComparison.Ordinal) ? 2 : 0)], shell.FullCommandText, anywhere)),
        PermissionRequestWrite write => rule.Kind == "write" && CoversPath(rule.Argument, write.FileName, anywhere),
        PermissionRequestRead read => rule.Kind == "read" && CoversPath(rule.Argument, read.Path, anywhere, search),
        PermissionRequestMcp mcp => string.Equals(rule.Kind, mcp.ServerName, StringComparison.OrdinalIgnoreCase)
            && (rule.Argument is null || rule.Argument == mcp.ToolName),
        PermissionRequestCustomTool tool => rule.Kind == "custom-tool" && (rule.Argument is null || rule.Argument == tool.ToolName),
        _ => false
    };

    private static bool CoversCommand(string prefix, string command, bool anywhere)
    {
        const string word = """(?:[^\s"']|"[^"]*"|'[^']*')+""";
        var words = prefix.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape).ToArray();
        // A rule on "git push" also holds for git.exe push, and for git -C docs --no-pager push.
        return anywhere
            ? Regex.IsMatch(command, $"""(?<![\w.-]){words[0]}(?:\.(?:exe|cmd|bat|ps1))?["']?"""
                + string.Concat(words.Skip(1).Select(next => $@"(?:\s+-{word}(?:\s+(?!-){word})?)*\s+{next}")) + @"(?![\w-])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            : StandsAlone(command) && Regex.IsMatch(command, $@"^\s*{string.Join(@"\s+", words)}(?!\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool StandsAlone(string command) => command.IndexOfAny([';', '|', '&', '<', '>', '`', '$', '(', '{', '\n', '\r']) < 0;

    /// <summary>What "Always allow" would remember of a command ("git push", "ls"), or null when it does more than one thing.</summary>
    public static string? CommandName(string command)
    {
        var words = command.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        if (!StandsAlone(command) || words.Length == 0 || !words[0].All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            return null;
        // For a tool with subcommands the first word alone would allow far more than what was asked.
        return words.Length > 1 && words[1].All(static c => char.IsAsciiLetter(c) || c == '-') && words[1][0] != '-'
            ? $"{words[0]} {words[1]}" : words[0];
    }

    private bool CoversPath(string? target, string path, bool anywhere, bool search = false)
    {
        if (target is null)
            return true;
        // Some agents write C:\notes as /C:/notes.
        string Full(string name) => Path.GetFullPath(Path.Combine(folder ?? "", Regex.Replace(name, "^/(?=[A-Za-z]:)", ""))).Replace('\\', '/').TrimEnd('/');
        var requested = Full(path);
        if (search && !File.Exists(requested))
        {
            // The CLI can't exclude a protected subtree. A relative restriction can occur under any
            // folder; an absolute one must overlap the search root, up to its first wildcard.
            if (!Path.IsPathFullyQualified(target))
                return true;
            var root = requested + "/";
            var restricted = Full(target);
            var wildcard = restricted.IndexOf('*');
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (restricted.StartsWith(root, comparison)
                || wildcard >= 0 && root.StartsWith(restricted[..wildcard], comparison))
                return true;
        }
        var pattern = Regex.Escape(anywhere ? target.Replace('\\', '/').Trim('/') : Full(target)).Replace(@"\*", ".*");
        return Regex.IsMatch(requested, $"{(anywhere ? "(^|/)" : "^")}{pattern}(/|$)",
            RegexOptions.CultureInvariant | (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None));
    }

    // Shell(git push), Write(docs), Mcp(server/tool), CustomTool(lumi_fetch), or a bare Shell for all of them.
    private static PermissionRule ReadPattern(string pattern)
    {
        var open = pattern.IndexOf('(');
        var target = open < 0 ? null : pattern[(open + 1)..^1];
        switch (open < 0 ? pattern : pattern[..open])
        {
            case "Shell":
                return new() { Kind = "shell", Argument = target };
            case "Write" or "Edit":
                return new() { Kind = "write", Argument = target };
            case "Read":
                return new() { Kind = "read", Argument = target };
            case "CustomTool":
                return new() { Kind = "custom-tool", Argument = target };
            default:
                var slash = target?.IndexOf('/') ?? -1;
                return slash < 0 ? new() { Kind = target ?? pattern } : new() { Kind = target![..slash], Argument = target[(slash + 1)..] };
        }
    }

    public static string? ToolCallId(PermissionRequest request) => request switch
    {
        PermissionRequestShell shell => shell.ToolCallId,
        PermissionRequestWrite write => write.ToolCallId,
        PermissionRequestRead read => read.ToolCallId,
        PermissionRequestMcp mcp => mcp.ToolCallId,
        PermissionRequestCustomTool tool => tool.ToolCallId,
        _ => null
    };

    /// <summary>The card a person answers, as Copilot's runtime describes the same request.</summary>
    public static PermissionPromptRequest Prompt(PermissionRequest request) => request switch
    {
        PermissionRequestShell shell => new PermissionPromptRequestCommands
        {
            ToolCallId = shell.ToolCallId, FullCommandText = shell.FullCommandText, Intention = shell.Intention,
            CommandIdentifiers = CommandName(shell.FullCommandText) is { } name ? [name] : [],
            CanOfferSessionApproval = shell.CanOfferSessionApproval, ManagedApprovalRequired = shell.ManagedApprovalRequired
        },
        PermissionRequestWrite write => new PermissionPromptRequestWrite
        {
            ToolCallId = write.ToolCallId, FileName = write.FileName, Intention = write.Intention, Diff = write.Diff,
            NewFileContents = write.NewFileContents, CanOfferSessionApproval = write.CanOfferSessionApproval,
            ManagedApprovalRequired = write.ManagedApprovalRequired
        },
        PermissionRequestRead read => new PermissionPromptRequestRead
        {
            ToolCallId = read.ToolCallId, Path = read.Path, Intention = read.Intention, ManagedApprovalRequired = read.ManagedApprovalRequired
        },
        PermissionRequestMcp mcp => new PermissionPromptRequestMcp
        {
            ToolCallId = mcp.ToolCallId, ServerName = mcp.ServerName, ToolName = mcp.ToolName, ToolTitle = mcp.ToolTitle, Args = mcp.Args
        },
        PermissionRequestCustomTool tool => new PermissionPromptRequestCustomTool
        {
            ToolCallId = tool.ToolCallId, ToolName = tool.ToolName, ToolDescription = tool.ToolDescription, Args = tool.Args
        },
        _ => throw new NotSupportedException(request.Kind)
    };
}
