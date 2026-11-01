using System.Security.Cryptography;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class SplashHostTests
{
    [Theory]
    [InlineData("/host.html")]
    [InlineData("/host.js")]
    [InlineData("/splash/nju-splash.js")]
    [InlineData("/svg/nju-beidalou.svg")]
    [InlineData("/svg/nju-nandaxing.svg")]
    [InlineData("/svg/nju-duxia.svg")]
    [InlineData("/svg/nju-suzhou.svg")]
    public void Only_bundled_local_resources_are_allowed(string path) =>
        Assert.True(SplashHostPolicy.IsAllowedResource("https://splash.qqai.local" + path));

    [Theory]
    [InlineData("https://example.com/host.html")]
    [InlineData("http://splash.qqai.local/host.html")]
    [InlineData("file:///host.html")]
    [InlineData("https://splash.qqai.local/host.html?x=1")]
    [InlineData("https://splash.qqai.local:1234/host.js")]
    [InlineData("https://user@splash.qqai.local/host.js")]
    [InlineData("https://splash.qqai.local/svg/other.svg")]
    [InlineData("https://splash.qqai.local/host.html#x")]
    public void External_and_unlisted_content_is_blocked(string uri) =>
        Assert.False(SplashHostPolicy.IsAllowedResource(uri));

    [Fact]
    public void Navigation_cannot_leave_the_host_page()
    {
        Assert.True(SplashHostPolicy.IsHostPage(SplashHostPolicy.PageUrl));
        Assert.False(SplashHostPolicy.IsHostPage("https://splash.qqai.local/host.js"));
        Assert.False(SplashHostPolicy.IsHostPage(SplashHostPolicy.PageUrl + "?external=1"));
    }

    [Theory]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2Splash")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2Splash\")]
    [InlineData(@"d:\qq-ai-assistant\temp\webview2splash")]
    public void Actual_profile_readback_must_match_the_exact_managed_D_directory(string path) =>
        Assert.True(SplashHostPolicy.IsExpectedCacheDirectory(path));

    [Theory]
    [InlineData(@"C:\Users\synthetic\AppData\Local\WebView2Splash")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2Splash2")]
    [InlineData(@"D:\QQ-AI-Assistant\Data\State")]
    [InlineData(@".\Temp\WebView2Splash")]
    [InlineData("")]
    public void Environment_overrides_cannot_redirect_the_profile(string path) =>
        Assert.False(SplashHostPolicy.IsExpectedCacheDirectory(path));

    [Fact]
    public void Background_arguments_are_a_fixed_allowlist_and_keep_browser_security_enabled()
    {
        Assert.Equal(new[] { "--disable-component-update", "--disable-background-networking",
            "--disable-domain-reliability", "--disable-sync" }, SplashHostPolicy.BrowserArguments.Split(' '));
        Assert.DoesNotContain("sandbox", SplashHostPolicy.BrowserArguments);
        Assert.DoesNotContain("certificate", SplashHostPolicy.BrowserArguments);
        Assert.DoesNotContain("disable-web-security", SplashHostPolicy.BrowserArguments);
    }

    [Fact]
    public void Initialization_is_single_attempt_and_failure_invalidates_every_late_continuation()
    {
        var lifetime = new SplashAnimationLifetime();
        Assert.True(lifetime.TryStart(out var generation)); Assert.True(lifetime.CanContinue(generation));
        Assert.False(lifetime.TryStart(out _));
        Assert.True(lifetime.TryFail()); Assert.False(lifetime.CanContinue(generation));
        Assert.False(lifetime.TryFail()); Assert.False(lifetime.TryStart(out _));
        Assert.True(lifetime.TryStop()); Assert.False(lifetime.TryStop());
    }

    [Fact]
    public void Close_during_initialization_prevents_late_browser_or_UI_revival()
    {
        var lifetime = new SplashAnimationLifetime();
        Assert.True(lifetime.TryStart(out var generation)); Assert.True(lifetime.TryStop());
        Assert.False(lifetime.CanContinue(generation)); Assert.False(lifetime.TryFail());
        Assert.False(lifetime.TryStart(out _)); Assert.False(lifetime.TryStop());
    }

    [Fact]
    public void Close_before_initialization_never_starts_a_browser()
    {
        var lifetime = new SplashAnimationLifetime();
        Assert.True(lifetime.TryStop()); Assert.False(lifetime.TryStart(out _));
        Assert.False(lifetime.CanContinue(0));
    }

    [Fact]
    public void Original_v6_module_is_byte_identical()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "Assets", "LandmarksV6", "splash", "nju-splash.js");
        Assert.Equal("23EE5C948FC25665B78AB03D0E688DE46FB7BEDCF1E2E299D1E0C1B1B542069A",
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
    }

    [Fact]
    public void Wrapper_uses_original_loader_northern_building_first_and_graceful_stop()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "Assets", "LandmarksV6", "host.js");
        var source = File.ReadAllText(file);
        Assert.Contains("import { createLoader } from './splash/nju-splash.js'", source);
        Assert.Contains("['beidalou', 'nandaxing', 'duxia', 'suzhou']", source);
        Assert.Contains("await loader.stop();", source);
        Assert.Contains("loader?.destroy();", source);
        Assert.DoesNotContain("requestAnimationFrame", source);
        Assert.DoesNotContain("stroke", source);
        Assert.DoesNotContain(".animate(", source);
    }

    [Fact]
    public void Wrapper_styles_only_container_and_labels_not_loader_internals()
    {
        var html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "LandmarksV6", "host.html"));
        Assert.Contains("background:#6A005E", html);
        Assert.DoesNotContain("stroke", html);
        Assert.DoesNotContain("transform", html);
        Assert.DoesNotContain("opacity", html);
        Assert.DoesNotContain("data-nju", html);
        Assert.DoesNotContain("svg", html);
    }

    [Fact]
    public void Browser_surface_contains_only_the_original_loader_and_no_overlay_labels()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "Assets", "LandmarksV6");
        var html = File.ReadAllText(Path.Combine(assets, "host.html"));
        var script = File.ReadAllText(Path.Combine(assets, "host.js"));
        Assert.Contains("#splash{width:100%;height:100%}", html);
        Assert.DoesNotContain("position:absolute", html);
        Assert.DoesNotContain("<header", html);
        Assert.DoesNotContain("<footer", html);
        Assert.DoesNotContain("id=\"stage\"", html);
        Assert.DoesNotContain("id=\"elapsed\"", html);
        Assert.DoesNotContain("setStage", script);
        Assert.DoesNotContain("setInterval", script);
    }
}
