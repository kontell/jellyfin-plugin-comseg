using Jellyfin.Plugin.Comseg.Api;
using Jellyfin.Plugin.Comseg.Configuration;
using Xunit;

namespace Jellyfin.Plugin.Comseg.Tests;

/// <summary>The settings page checks what it shows, saved or not; a check without settings checks the saved ones.</summary>
public class CheckRequestTests
{
    private static PluginConfiguration Saved() => new()
    {
        ComskipPath = "/opt/comskip/comskip",
        IniPath = "/etc/comskip.ini",
        Profiles = [new ChannelProfile { Name = "RTÉ", Channels = "RTE One" }],
    };

    [Fact]
    public void SettingsLeftOutKeepTheSavedOnes()
    {
        var saved = Saved();
        var config = new ComsegController.CheckRequest().Apply(saved);
        Assert.Equal("/opt/comskip/comskip", config.ComskipPath);
        Assert.Equal("/etc/comskip.ini", config.IniPath);
        Assert.Same(saved.Profiles, config.Profiles);
    }

    [Fact]
    public void SettingsGivenAreCheckedAndTheSavedOnesStayAsTheyAre()
    {
        var saved = Saved();
        var config = new ComsegController.CheckRequest
        {
            ComskipPath = " /usr/local/bin/comskip ",
            IniPath = string.Empty,
            Profiles = [new ChannelProfile { Name = "Sky", Groups = "Sky Sports" }, null!],
        }.Apply(saved);

        Assert.Equal("/usr/local/bin/comskip", config.ComskipPath);
        Assert.Equal(string.Empty, config.IniPath);
        Assert.Equal("Sky", Assert.Single(config.Profiles).Name);
        Assert.Equal("/opt/comskip/comskip", saved.ComskipPath);
        Assert.Equal("/etc/comskip.ini", saved.IniPath);
        Assert.Equal("RTÉ", Assert.Single(saved.Profiles).Name);
    }

    [Fact]
    public void ABlankExecutableKeepsTheSavedOne()
    {
        var config = new ComsegController.CheckRequest { ComskipPath = "  " }.Apply(Saved());
        Assert.Equal("/opt/comskip/comskip", config.ComskipPath);
    }
}
