using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml;

namespace Lumi.ChatUI;

/// <summary>What a chat shows of Lumi's work: reasoning, steps, changed files and the "Worked for" line.</summary>
public sealed partial class WorkCardTemplates : DataTemplates
{
    public WorkCardTemplates() => AvaloniaXamlLoader.Load(this);
}