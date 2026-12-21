using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileLocalizationTests
{
    [Fact]
    public void All1579MobileLocalizationUnits_ResolveNonEmptyInEnUsAndZhCn()
    {
        var allKeys = Enum.GetValues<MobileLangResourceKind>();
        Assert.Equal(1579, allKeys.Length);

        MobileLangResources.SetLanguage("en-US");
        Assert.Equal("en-US", MobileLangResources.CurrentLanguage);
        foreach (var key in allKeys)
        {
            var en = MobileLangResources.Get(key);
            Assert.False(string.IsNullOrWhiteSpace(en), $"Empty en-US text for {key}");
        }

        MobileLangResources.SetLanguage("zh-CN");
        Assert.Equal("zh-CN", MobileLangResources.CurrentLanguage);
        foreach (var key in allKeys)
        {
            var zh = MobileLangResources.Get(key);
            Assert.False(string.IsNullOrWhiteSpace(zh), $"Empty zh-CN text for {key}");
        }

        // Spot-check real bilingual divergence across core mobile tabs and settings.
        Assert.NotEqual(
            MobileLangResources.Get(MobileLangResourceKind.TabActivity, "en-US"),
            MobileLangResources.Get(MobileLangResourceKind.TabActivity, "zh-CN"));
        Assert.NotEqual(
            MobileLangResources.Get(MobileLangResourceKind.SettingsTitle, "en-US"),
            MobileLangResources.Get(MobileLangResourceKind.SettingsTitle, "zh-CN"));
    }

    [Fact]
    public void PreferencesLanguageSwitch_LiveUpdatesResourcesAndMountedShell()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var events = new List<string>();
        void Handler(object? sender, string lang) => events.Add(lang);
        MobileLangResources.LanguageChanged += Handler;
        try
        {
            MobilePreferences.Current.LanguageMode = MobileLanguageMode.EnUS;
            session.PumpFrames(2);
            phone.Host.RunFrame();
            Assert.Equal("en-US", MobileLangResources.CurrentLanguage);
            Assert.Equal("Activity", MobileLangResources.Get(MobileLangResourceKind.TabActivity));

            MobilePreferences.Current.LanguageMode = MobileLanguageMode.ZhCN;
            session.PumpFrames(2);
            phone.Host.RunFrame();
            Assert.Equal("zh-CN", MobileLangResources.CurrentLanguage);
            Assert.NotEqual("Activity", MobileLangResources.Get(MobileLangResourceKind.TabActivity));
            Assert.Contains("zh-CN", events);
        }
        finally
        {
            MobileLangResources.LanguageChanged -= Handler;
        }
    }

    [Fact]
    public void SharedLinkedAssets_AreEmbeddedAndReadable()
    {
        Assert.True(MobileAssets.HasLogoPng);
        Assert.True(MobileAssets.HasPixelIconsJson);
        Assert.True(MobileAssets.HasModelIconsJson);
        Assert.True(MobileAssets.HasConnectorIconsJson);
        Assert.True(MobileAssets.AgentLogoIds.Count >= 20);
        Assert.Contains("claude", MobileAssets.AgentLogoIds);
        Assert.Contains("codex", MobileAssets.AgentLogoIds);
        Assert.True(MobileAssets.CountJsonArrayOrObjectEntries("Octopus.Mobile.Assets.PixelIcons.pixel-icons.json") > 0);
        Assert.True(MobileAssets.CountJsonArrayOrObjectEntries("Octopus.Mobile.Assets.ModelIcons.model-icons.json") > 0);
        Assert.True(MobileAssets.CountJsonArrayOrObjectEntries("Octopus.Mobile.Assets.ConnectorIcons.connector-icons.json") > 0);
    }
}
