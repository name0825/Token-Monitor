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
        Assert.Equal("—", vm.AntigravityThirdParty.WeeklyText);
        Assert.True(vm.AntigravityThirdParty.HasError);
        Assert.Equal("최근 갱신에 주간 데이터 없음", vm.AntigravityThirdParty.ErrorText);
    }

    [Fact]
    public void Apply_PartialAntigravityResult_MarksMissingWindowsAndGroupsUntilTheyReturn()
    {
        var vm = new OverlayViewModel();
        var now = DateTimeOffset.UtcNow;
        UsageSnapshot[] complete =
        [
            new(Tool.Antigravity, UsageWindow.FiveHour, 25, now.AddHours(2), now, UsageOrigin.Cli, AntigravityGroups.Gemini),
            new(Tool.Antigravity, UsageWindow.Weekly, 10, now.AddDays(5), now, UsageOrigin.Cli, AntigravityGroups.Gemini),
            new(Tool.Antigravity, UsageWindow.FiveHour, 40, now.AddHours(3), now, UsageOrigin.Cli, AntigravityGroups.ThirdParty),
            new(Tool.Antigravity, UsageWindow.Weekly, 20, now.AddDays(6), now, UsageOrigin.Cli, AntigravityGroups.ThirdParty),
        ];
        vm.Apply(Tool.Antigravity, UsageResult.Success(complete), now);

        var partialAt = now.AddMinutes(1);
        var freshWeekly = complete[1] with { UsedPercent = 12, ObservedAt = partialAt };
        vm.Apply(Tool.Antigravity, UsageResult.Success([freshWeekly]), partialAt);

        Assert.Equal(25, vm.AntigravityGemini.FiveHourPercent);
        Assert.Equal(12, vm.AntigravityGemini.WeeklyPercent);
        Assert.True(vm.AntigravityGemini.HasError);
        Assert.Equal("최근 갱신에 5시간 데이터 없음", vm.AntigravityGemini.ErrorText);
        Assert.Equal(40, vm.AntigravityThirdParty.FiveHourPercent);
        Assert.Equal(20, vm.AntigravityThirdParty.WeeklyPercent);
        Assert.True(vm.AntigravityThirdParty.HasError);
        Assert.Equal("최근 갱신에 그룹 데이터 없음", vm.AntigravityThirdParty.ErrorText);

        var recoveredAt = partialAt.AddMinutes(1);
        var recovered = complete.Select(snapshot => snapshot with { ObservedAt = recoveredAt }).ToArray();
        vm.Apply(Tool.Antigravity, UsageResult.Success(recovered), recoveredAt);

        Assert.False(vm.AntigravityGemini.HasError);
        Assert.Empty(vm.AntigravityGemini.ErrorText);
        Assert.False(vm.AntigravityThirdParty.HasError);
        Assert.Empty(vm.AntigravityThirdParty.ErrorText);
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
