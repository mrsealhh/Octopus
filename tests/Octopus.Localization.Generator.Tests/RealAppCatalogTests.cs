using Octopus.App.Localization;

namespace Octopus.Localization.Generator.Tests;

[Collection("AppLangResourcesStaticState")]
public sealed class RealAppCatalogTests : IDisposable
{
    public RealAppCatalogTests()
    {
        AppLangResources.SetLanguage("en-US");
    }

    public void Dispose()
    {
        AppLangResources.SetLanguage("en-US");
    }

    [Fact]
    public void RealCatalog_ContainsAllEntriesInEnglishAndChinese()
    {
        var allMembers = Enum.GetValues<AppLangResourceKind>();
        Assert.Equal(3199, allMembers.Length);

        Assert.Equal("en-US", AppLangResources.SourceLanguage);
        Assert.Contains("en-US", AppLangResources.SupportedLanguages);
        Assert.Contains("zh-CN", AppLangResources.SupportedLanguages);

        foreach (var member in allMembers)
        {
            var en = AppLangResources.Get(member, "en-US");
            var zh = AppLangResources.Get(member, "zh-CN");
            Assert.False(string.IsNullOrEmpty(en), $"Missing en-US text for {member}");
            Assert.False(string.IsNullOrEmpty(zh), $"Missing zh-CN text for {member}");
        }
    }

    [Fact]
    public void SetLanguage_SwitchesBetweenEnglishAndChineseAndRaisesEventOnce()
    {
        var events = new List<string>();
        void OnLanguageChanged(object? sender, string language) => events.Add(language);

        AppLangResources.LanguageChanged += OnLanguageChanged;
        try
        {
            Assert.Equal("en-US", AppLangResources.CurrentLanguage);
            Assert.Equal("Settings", AppLangResources.Get(AppLangResourceKind.Settings));
            Assert.Equal("Toggle sidebar", AppLangResources.Get(AppLangResourceKind.ToggleSidebar));

            AppLangResources.SetLanguage("zh-CN");
            Assert.Equal("zh-CN", AppLangResources.CurrentLanguage);
            Assert.Equal("zh", AppLangResources.CurrentCulture.TwoLetterISOLanguageName);
            Assert.Equal("设置", AppLangResources.Get(AppLangResourceKind.Settings));
            Assert.Equal("切换侧边栏", AppLangResources.Get(AppLangResourceKind.ToggleSidebar));
            Assert.Equal(["zh-CN"], events);

            // Setting the same language again (with different casing/separator) is a no-op.
            AppLangResources.SetLanguage("zh_cn");
            Assert.Single(events);

            // Prefix resolution maps bare "en" -> "en-US".
            AppLangResources.SetLanguage("en");
            Assert.Equal("en-US", AppLangResources.CurrentLanguage);
            Assert.Equal("Settings", AppLangResources.Get(AppLangResourceKind.Settings));
            Assert.Equal(["zh-CN", "en-US"], events);
        }
        finally
        {
            AppLangResources.LanguageChanged -= OnLanguageChanged;
        }
    }

    [Fact]
    public void Format_SubstitutesArgumentsInCurrentAndExplicitLanguages()
    {
        AppLangResources.SetLanguage("en-US");
        Assert.Equal(
            "3 hosts from ~/.ssh/config. Choose one when you add a project.",
            AppLangResources.Format(AppLangResourceKind.SettingsSshSubtitle, 3));
        Assert.Equal(
            "来自 ~/.ssh/config 的 3 个主机。新建项目时可以选择它们。",
            AppLangResources.Format(AppLangResourceKind.SettingsSshSubtitle, "zh-CN", 3));

        AppLangResources.SetLanguage("zh-CN");
        Assert.Equal(
            "文件超过 50 MB，不复制到本机。",
            AppLangResources.Format(AppLangResourceKind.RemoteFileTooLarge, 50));
    }

    [Fact]
    public void Get_PreservesSignificantWhitespaceAndSpecialCharacters()
    {
        Assert.Equal(", ", AppLangResources.Get(AppLangResourceKind.ListSeparator, "en-US"));
        Assert.Equal("Ours: ", AppLangResources.Get(AppLangResourceKind.GitConflictOursPrefix, "en-US"));
        Assert.Equal("  |  Theirs: ", AppLangResources.Get(AppLangResourceKind.GitConflictTheirsPrefix, "en-US"));
        Assert.Equal("  |  对方：", AppLangResources.Get(AppLangResourceKind.GitConflictTheirsPrefix, "zh-CN"));
    }

    [Fact]
    public void TrySetLanguage_AndSetLanguage_RejectUnsupportedLanguage()
    {
        Assert.False(AppLangResources.TrySetLanguage(null));
        Assert.False(AppLangResources.TrySetLanguage(""));
        Assert.False(AppLangResources.TrySetLanguage("fr-FR"));
        Assert.Equal("en-US", AppLangResources.CurrentLanguage);

        Assert.Throws<ArgumentException>(() => AppLangResources.SetLanguage("ja-JP"));

        // Explicit language Get falls back to source language when unknown.
        Assert.Equal("Settings", AppLangResources.Get(AppLangResourceKind.Settings, "fr-FR"));
    }
}
