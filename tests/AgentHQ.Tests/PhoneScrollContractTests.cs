using System.Net;
using Xunit;

namespace AgentHQ.Tests;

/// <summary>
/// Phone-scroll contract for the HQ web UI. A CSS/HTML check can fail the old bug
/// (board clipped, login always going to /). It cannot prove a finger moved the page —
/// that proof is the implement-hub touch probe, not this class.
/// </summary>
public class PhoneScrollContractTests(AgentHQApp app) : IClassFixture<AgentHQApp>
{
    [Fact]
    public async Task PhoneCssMakesMainTheBoardScrollerWithoutClippingBuild()
    {
        var css = await app.Client.GetStringAsync("/ui.css");

        // Desktop body stays overflow-hidden; main already scrolls to Build. The phone rule is the 560px breakpoint.
        Assert.Contains("body {\n  margin: 0; background: var(--bg); color: var(--text);\n  display: grid; grid-template-rows: 52px minmax(0, 1fr); overflow: hidden;", css);
        Assert.Contains("main { display: block; position: relative; min-height: 0; overflow-y: auto; overflow-x: hidden; }", css);
        Assert.Contains("#board { display: flex; flex-direction: column; height: 100%; min-height: 0; flex: none; }", css);

        var phone = MediaBlock(css, "@media (max-width: 560px)");
        Assert.Contains("overflow-y: auto", phone);
        Assert.Contains("main {", phone);
        Assert.DoesNotContain("overflow: hidden", ExtractRule(phone, "main"));
        // Build is not given its own short scroller as the default phone fix.
        Assert.DoesNotContain("#build-panel", phone);
        Assert.Contains("#board { height: auto;", phone);
        Assert.Contains("touch-action: pan-y", phone);
    }

    [Fact]
    public async Task LoginHtmlReadsNextAndAllowListsSameOriginPath()
    {
        var html = await app.Client.GetStringAsync("/login");
        Assert.Contains("URLSearchParams(location.search).get(\"next\")", html);
        Assert.Contains("loginReturnPath", html);
        Assert.Contains("next.startsWith(\"/\")", html);
        Assert.Contains("next.startsWith(\"//\")", html);
        Assert.Contains("next.includes(\"\\\\\")", html);
        Assert.Contains("next.includes(\"://\")", html);
        Assert.Contains("location.href = returnTo", html);
        Assert.DoesNotContain("location.href = \"/\"", html);
    }

    [Fact]
    public async Task HtmlLoginRedirectIncludesNextAndOriginalQuery()
    {
        var nav = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get,
            "/summary?from=2026-12-01&to=2026-12-20",
            configure: m => m.Headers.Accept.ParseAdd("text/html"));
        Assert.Equal(HttpStatusCode.Found, nav.StatusCode);
        var location = nav.Headers.Location?.ToString();
        Assert.NotNull(location);
        Assert.StartsWith("/login?next=", location);
        var next = Uri.UnescapeDataString(location!["/login?next=".Length..]);
        Assert.Equal("/summary?from=2026-12-01&to=2026-12-20", next);

        var root = await FeatureSummaryHarness.LanAsync(app, HttpMethod.Get, "/",
            configure: m => m.Headers.Accept.ParseAdd("text/html"));
        Assert.Equal("/login?next=" + Uri.EscapeDataString("/"), root.Headers.Location?.ToString());
    }

    [Fact]
    public async Task SummaryCssKeepsBodyOverflowVisible()
    {
        var css = await app.Client.GetStringAsync("/summary.css");
        Assert.Contains("overflow: visible", css);
        Assert.DoesNotContain("overflow: hidden", css);
        Assert.DoesNotContain("overflow-y: hidden", css);
    }

    /// <summary>Slice one @media block, including nested braces, from a stylesheet.</summary>
    internal static string MediaBlock(string css, string header)
    {
        var start = css.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0, "missing " + header);
        var open = css.IndexOf('{', start);
        Assert.True(open >= 0, header + " has no body");
        var depth = 0;
        for (var i = open; i < css.Length; i++)
        {
            if (css[i] == '{') depth++;
            else if (css[i] == '}')
            {
                depth--;
                if (depth == 0) return css[open..(i + 1)];
            }
        }
        Assert.Fail(header + " is unclosed");
        return "";
    }

    internal static string ExtractRule(string block, string selector)
    {
        var start = block.IndexOf(selector + " {", StringComparison.Ordinal);
        if (start < 0) start = block.IndexOf(selector + "{", StringComparison.Ordinal);
        Assert.True(start >= 0, "missing rule " + selector);
        var open = block.IndexOf('{', start);
        var close = block.IndexOf('}', open);
        Assert.True(close > open, "unclosed rule " + selector);
        return block[open..(close + 1)];
    }
}
