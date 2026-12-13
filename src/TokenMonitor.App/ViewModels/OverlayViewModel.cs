using TokenMonitor.Core;

namespace TokenMonitor.App.ViewModels;

public sealed class OverlayViewModel
{
    public OverlayViewModel()
    {
        Claude = new ToolUsageViewModel(Tool.Claude);
        Codex = new ToolUsageViewModel(Tool.Codex);
        AntigravityGemini = new ToolUsageViewModel(Tool.Antigravity, AntigravityGroups.Gemini, "AGY Gem");
        AntigravityThirdParty = new ToolUsageViewModel(Tool.Antigravity, AntigravityGroups.ThirdParty, "AGY 3P");
        Tools = [Claude, Codex, AntigravityGemini, AntigravityThirdParty];
    }

    public ToolUsageViewModel Claude { get; }

    public ToolUsageViewModel Codex { get; }

    public ToolUsageViewModel AntigravityGemini { get; }

    public ToolUsageViewModel AntigravityThirdParty { get; }

    public IReadOnlyList<ToolUsageViewModel> Tools { get; }

    public void Apply(Tool tool, UsageResult result, DateTimeOffset observedAt)
    {
        switch (tool)
        {
            case Tool.Claude:
                Claude.Apply(result, observedAt);
                break;
            case Tool.Codex:
                Codex.Apply(result, observedAt);
                break;
            case Tool.Antigravity:
                AntigravityGemini.Apply(result, observedAt);
                AntigravityThirdParty.Apply(result, observedAt);
                break;
        }
    }

    public void Tick(DateTimeOffset now)
    {
        foreach (ToolUsageViewModel tool in Tools)
        {
            tool.Render(now);
        }
    }
}
