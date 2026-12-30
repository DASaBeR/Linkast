// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Linkast.App.Services;
using Microsoft.Web.WebView2.Core;

namespace Linkast.App.Tests;

/// <summary>Custom CSS of a web overlay, in a real page.</summary>
public sealed class WebOverlayCssTests
{
    // A red page whose own rule comes after the user's would without re-adding it.
    private const string Page = "data:text/html,<style>body{margin:0;background:red}</style><body></body>";

    [SkippableFact]
    public async Task Css_changes_the_page_at_once_survives_a_reload_and_can_be_removed()
    {
        Skip.If(Environment.GetEnvironmentVariable("CI") is not null, "Web overlays need a graphics card, which build machines lack.");
        try
        {
            _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Skip.If(true, "WebView2 Runtime not available on machine.");
        }

        var id = "csstest" + Guid.NewGuid().ToString("N");
        try
        {
            await OnUiThreadAsync(async () =>
            {
                await using var page = await WebOverlayRenderer.CreateAsync(id, Page, 200, 100);
                page.SetCss("body::after { content: \"</style>'\\\\\"; }\nbody { background: lime; }"); // set before the page has loaded
                await ShowsAsync(page, (0, 255, 0));
                page.SetCss("body { background: blue; }");
                await ShowsAsync(page, (0, 0, 255));
                page.Reload();
                await Task.Delay(1000);
                await ShowsAsync(page, (0, 0, 255));
                page.SetCss(null);
                await ShowsAsync(page, (255, 0, 0));
            });
        }
        finally
        {
            await DeleteAsync(Path.Combine(App.DataDirectory, "WebView2", id));
        }
    }

    private static async Task ShowsAsync(WebOverlayRenderer page, (byte R, byte G, byte B) expected)
    {
        var frame = new byte[page.Width * page.Height * 4];
        var at = ((page.Height - 5) * page.Width + page.Width - 5) * 4; // away from any text
        var clock = Stopwatch.StartNew();
        (byte, byte, byte) seen = default;
        while (clock.Elapsed.TotalSeconds < 10)
        {
            if (page.CopyLatest(frame) && (seen = (frame[at + 2], frame[at + 1], frame[at])) == expected)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Equal(expected, seen);
    }

    private static Task OnUiThreadAsync(Func<Task> work)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(ui));
            _ = ui.InvokeAsync(async () =>
            {
                try
                {
                    await work();
                    done.SetResult();
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
                finally
                {
                    ui.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    /// <summary>The page's browser process lets go of its folder a moment after it is closed.</summary>
    private static async Task DeleteAsync(string folder)
    {
        for (var i = 0; i < 50 && Directory.Exists(folder); i++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100);
            }
        }
    }
}
