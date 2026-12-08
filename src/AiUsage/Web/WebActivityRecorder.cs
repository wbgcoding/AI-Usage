using Microsoft.Web.WebView2.Core;
using AiUsage.Services;

namespace AiUsage.Web;

/// <summary>
/// Notes every address a built-in browser talks to (the sign-in page, its popup and the hidden reader
/// that runs the fetch scripts) in the <see cref="NetworkActivityLog"/>, filed under the provider the
/// browser belongs to. Only the host of a request is handed over; the request itself is never read,
/// changed or kept.
/// </summary>
internal static class WebActivityRecorder
{
    /// <summary>Counts the requests of <paramref name="core"/> from now on: page loads, frames, scripts
    /// and the fetch calls of the app's own scripts. Call it once right after the browser is created.
    /// <paramref name="group"/> is the provider id or account key the browser reads for.
    /// <paramref name="skipDecoration"/> is for the hidden reader, which never shows its page: pictures,
    /// media and fonts are answered with an empty "not found" at once, never fetched and never counted.</summary>
    internal static void Attach(CoreWebView2 core, string? group, bool skipDecoration = false) =>
        Attach(core, NetworkActivityLog.Shared, group, skipDecoration);

    internal static void Attach(CoreWebView2 core, NetworkActivityLog log, string? group, bool skipDecoration = false)
    {
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            if (skipDecoration && IsDecoration(args.ResourceContext))
            {
                args.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                return;
            }

            RecordUri(log, args.Request.Uri, group);
        };
    }

    /// <summary>Whether a resource only dresses a page (a picture, a clip, a font) and no number of the
    /// hidden reader depends on it. Scripts, documents, style sheets, fetch calls and everything else stay.</summary>
    internal static bool IsDecoration(CoreWebView2WebResourceContext context) =>
        context is CoreWebView2WebResourceContext.Image or CoreWebView2WebResourceContext.Media
            or CoreWebView2WebResourceContext.Font;

    /// <summary>Notes the host of <paramref name="address"/>; only web addresses count (an internal
    /// page such as about:blank is no contact).</summary>
    internal static void RecordUri(NetworkActivityLog log, string? address, string? group = null)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            log.Record(uri, group);
    }
}
