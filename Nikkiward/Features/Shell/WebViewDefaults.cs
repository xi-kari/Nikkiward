using Microsoft.Web.WebView2.Core;

namespace Nikkiward.Features.Shell;

internal static class WebViewDefaults
{
    /// <summary>
    /// What a WebView2 shows before its page has painted. The default is white, which flashed on
    /// every page load; this dark base sits close to the skins' dark paper.
    /// </summary>
    internal static readonly Windows.UI.Color Background = Windows.UI.Color.FromArgb(255, 14, 18, 32);

    /// <summary>
    /// For the views that show only the app's own pages and cancel every navigation away from them.
    /// WebView2 otherwise asks the SmartScreen service about each page it opens and holds the page until
    /// the answer arrives, two seconds when the service cannot be reached. It keeps asking while any view
    /// on the same data folder still wants it, so every view sharing HomeWebView2 calls this.
    /// </summary>
    internal static void SkipReputationLookup(CoreWebView2Settings settings) => settings.IsReputationCheckingRequired = false;
}
