using Dydus.Core.Background;
using Dydus.Core.Logging;

namespace Dydus.Core.Tests.Background;

public class AppUpdateRuleTests
{
    private static AppVersion V(string text) => AppVersion.Parse(text)!;

    [Theory]
    [InlineData("0.7.3", "0.7.2", null)]
    [InlineData("0.7.2", "0.7.2-beta.1", null)]
    [InlineData("0.7.4", "0.7.2", "0.7.3")]
    [InlineData("0.7.3", "0.7.2", "0.7.1")]
    [InlineData("0.7.3", "0.7.2", "not a version")]
    public void Line_Shown(string latest, string running, string? closed) =>
        Assert.True(AppUpdateRule.ShowsLine(V(latest), V(running), closed));

    [Theory]
    [InlineData("0.7.2", "0.7.2", null)]
    [InlineData("0.7.1", "0.7.2", null)]
    [InlineData("0.7.3", "0.7.2", "0.7.3")]
    [InlineData("0.7.3", "0.7.2", "0.8.0")]
    public void Line_NotShown(string latest, string running, string? closed) =>
        Assert.False(AppUpdateRule.ShowsLine(V(latest), V(running), closed));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    public void Outcome_NoUpdateWasStarted(string? updatingTo) =>
        Assert.Null(AppUpdateRule.Outcome(updatingTo, V("0.7.2")));

    [Theory]
    [InlineData("0.7.3")]
    [InlineData("0.7.4")]
    public void Outcome_WentIn_NamesTheRunningVersion(string running) =>
        Assert.Equal(new AppUpdateOutcome(V(running), Installed: true), AppUpdateRule.Outcome("0.7.3", V(running)));

    [Fact]
    public void Outcome_DidNotGoIn_NamesTheMissingVersion() =>
        Assert.Equal(new AppUpdateOutcome(V("0.7.3"), Installed: false), AppUpdateRule.Outcome("0.7.3", V("0.7.2")));

    [Theory]
    [InlineData(LogKind.AppUpdate, "0.8.2", "0.8.2", true, LogResult.Succeeded)]
    [InlineData(LogKind.AppUpdate, "0.8.2", "0.8.3", true, LogResult.Succeeded)]
    [InlineData(LogKind.AppUpdate, "0.8.2", "0.8.1", true, LogResult.Failed)]
    [InlineData(LogKind.AppUpdate, "0.8.2", "0.8.1", false, null)] // A portable one says nothing about the installed app.
    [InlineData(LogKind.AppUpdate, null, "0.8.2", true, null)]
    [InlineData(LogKind.AppInstall, "0.8.2", "0.8.2", true, LogResult.Succeeded)]
    [InlineData(LogKind.AppInstall, "0.8.2", "0.8.1", true, LogResult.Failed)] // The one that was installed before.
    [InlineData(LogKind.AppInstall, "0.8.2", "0.8.2", false, LogResult.Failed)] // The portable one again.
    public void Ending_IsWhichAppOpensNext(LogKind kind, string? installs, string running, bool installedApp, LogResult? expected) =>
        Assert.Equal(expected, AppUpdateRule.Ending(kind, AppVersion.Parse(installs), V(running), installedApp)?.Result);
}
