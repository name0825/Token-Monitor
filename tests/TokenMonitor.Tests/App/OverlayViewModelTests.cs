using TokenMonitor.App.ViewModels;
using TokenMonitor.Core;

namespace TokenMonitor.Tests.App;

public class OverlayViewModelTests
{
    [Fact]
    public void Apply_RoutesToMatchingToolViewModel()
    {
        var vm = new OverlayViewModel();
        var now = DateTimeOffset.UtcNow;
        var claudeResult = UsageResult.Success([new UsageSnapshot(Tool.Claude, UsageWindow.FiveHour, 30, now.AddHours(1), now, UsageOrigin.Api)]);
        var codexResult = UsageResult.Success([new UsageSnapshot(Tool.Codex, UsageWindow.FiveHour, 70, now.AddHours(1), now, UsageOrigin.Log)]);
        var antigravityResult = UsageResult.Success([
            new UsageSnapshot(Tool.Antigravity, UsageWindow.FiveHour, 25, now.AddHours(2), now, UsageOrigin.Cli, AntigravityGroups.Gemini),
            new UsageSnapshot(Tool.Antigravity, UsageWindow.Weekly, 10, now.AddDays(5), now, UsageOrigin.Cli, AntigravityGroups.Gemini),
            new UsageSnapshot(Tool.Antigravity, UsageWindow.FiveHour, 40, now.AddHours(3), now, UsageOrigin.Cli, AntigravityGroups.ThirdParty),
        ]);

        vm.Apply(Tool.Claude, claudeResult, now);
        vm.Apply(Tool.Codex, codexResult, now);
        vm.Apply(Tool.Antigravity, antigravityResult, now);

        Assert.Equal(30, vm.Claude.FiveHourPercent);
        Assert.False(vm.Claude.HasError);
        Assert.Equal(70, vm.Codex.FiveHourPercent);
        Assert.False(vm.Codex.HasError);
        Assert.Equal(25, vm.AntigravityGemini.FiveHourPercent);
        Assert.Equal(10, vm.AntigravityGemini.WeeklyPercent);
        Assert.False(vm.AntigravityGemini.HasError);
        Assert.Equal(40, vm.AntigravityThirdParty.FiveHourPercent);
        Assert.False(vm.AntigravityThirdParty.HasError);
    }

    [Fact]
    public void Tools_ContainsClaudeCodexAndBothAntigravityGroups()
    {
        var vm = new OverlayViewModel();

        Assert.Equal([vm.Claude, vm.Codex, vm.AntigravityGemini, vm.AntigravityThirdParty], vm.Tools);
    }

    [Fact]
    public void Tick_RerendersBothToolsForCurrentTime()
    {
        var vm = new OverlayViewModel();
        var observedAt = DateTimeOffset.UtcNow;
        var resetsAt = observedAt.AddMinutes(1);
        vm.Apply(Tool.Claude, UsageResult.Success([new UsageSnapshot(Tool.Claude, UsageWindow.FiveHour, 50, resetsAt, observedAt, UsageOrigin.Api)]), observedAt);

        vm.Tick(resetsAt.AddSeconds(1));

        Assert.Equal(0, vm.Claude.FiveHourPercent);
        Assert.Equal("리셋됨", vm.Claude.FiveHourReset);
    }
}
