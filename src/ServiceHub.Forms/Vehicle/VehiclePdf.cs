using Microsoft.Playwright;

namespace ServiceHub.Forms;

internal static class VehiclePdf
{
    public static async Task<byte[]> Render(string html)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new()
        {
            ChromiumSandbox = true,
            Timeout = 15000,
            Channel = Environment.GetEnvironmentVariable("Forms__ChromiumChannel")
        });
        await using var context = await browser.NewContextAsync(new() { JavaScriptEnabled = false, Offline = true });
        var page = await context.NewPageAsync();
        await page.SetContentAsync(html, new() { Timeout = 10000 });
        return await page.PdfAsync(new() { PreferCSSPageSize = true, DisplayHeaderFooter = false });
    }
}
