using System.Collections.Generic;

namespace SpanCoder.Shell
{
    public enum HelpIllustrationKind
    {
        WorkspaceOverview,
        EditorAndGutter,
        SplitPanes,
        FindAndReplace,
        CommandPalette,
        Keybindings,
        GitAndDiff,
        DebuggingDap,
        TerminalAndOutput,
        AiAgentAndGhostText,
        ExtensionsSystem,
        RemoteAndCollab,
        HardwareAndUf2,
        VimAndZenMode
    }

    public sealed record HelpSection(
        string Heading,
        string Body,
        IReadOnlyList<string>? Bullets = null,
        string? CodeExample = null,
        string? Tip = null);

    public sealed record HelpShortcutRef(string CommandId, string Label, string FallbackShortcut);

    public sealed record HelpTopic(
        string Id,
        string Category,
        string Title,
        string Summary,
        HelpIllustrationKind Illustration,
        string IllustrationCaption,
        IReadOnlyList<string> Keywords,
        IReadOnlyList<HelpSection> Sections,
        IReadOnlyList<HelpShortcutRef> Shortcuts,
        IReadOnlyList<string> RelatedTopicIds,
        string? TryItCommandId = null,
        string? TryItLabel = null);
}
