using System;
using JockeyBox.ViewModels;
using Xunit;

namespace JockeyBox.Tests;

/// <summary>
/// The About window shortens the stamped revision for display. A build of
/// uncommitted code stamps <c>&lt;sha&gt;-dirty</c>; abbreviating the sha must keep
/// that tail, or the window reports a clean commit for an exe that is not one.
/// </summary>
public sealed class AboutViewModelTests
{
    [Fact]
    public void DirtyBuild_KeepsTheDirtyTailWhenAbbreviating()
    {
        var vm = new AboutViewModel(
            "2.2.0-m1+b5238579d1dd51e3c6845aeda696f51480cc940b-dirty");

        Assert.Equal("2.2.0-m1", vm.ProductVersion);
        Assert.Equal("b5238579-dirty", vm.Commit);
        Assert.EndsWith("-dirty", vm.Commit, StringComparison.Ordinal);
        Assert.Equal("version 2.2.0-m1 \u00b7 commit b5238579-dirty", vm.BuildLine);
    }

    [Fact]
    public void CleanBuild_AbbreviatesToEightCharsWithNoSuffix()
    {
        var vm = new AboutViewModel(
            "2.2.0-m1+b5238579d1dd51e3c6845aeda696f51480cc940b");

        Assert.Equal("2.2.0-m1", vm.ProductVersion);
        Assert.Equal("b5238579", vm.Commit);
        Assert.False(vm.Commit.EndsWith("-dirty", StringComparison.Ordinal));
        Assert.Equal("version 2.2.0-m1 \u00b7 commit b5238579", vm.BuildLine);
    }
}
