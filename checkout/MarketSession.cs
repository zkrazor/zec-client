using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System;
using System.IO;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ZecClient;

// Authentication stays in an ephemeral, first-party WebView2 profile. No host
// objects, DOM scraping, credential export or web-to-wallet messages.
internal sealed class MarketSession(WebView2 view) : IDisposable
{
    const string Origin = "https://zilkroad.com";
    const string Start = Origin + "/account";
    readonly DirectoryInfo profile = Directory.CreateTempSubdirectory("zec-checkout-");
    readonly CancellationTokenSource closed = new();
    CoreWebView2? browser;
    bool busy, disposed;
    byte[]? expectedOrderBody;

    internal static bool Allowed(string? source) =>
        source != null && !source.Contains('\\') && !source.Contains("..", StringComparison.Ordinal) &&
        Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == Origin &&
        uri.AbsolutePath is "/account" or "/account/" && uri.UserInfo.Length == 0;

    static bool IsDisallowedHost(string host)
    {
        if (string.IsNullOrEmpty(host) || host.StartsWith('.') || host.EndsWith('.') || !host.Contains('.'))
            return true;
        string bare = host.Trim('[', ']');
        if (IPAddress.TryParse(bare, out _)) return true;
        return bare.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            bare.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            bare.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            bare.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
            bare.EndsWith(".arpa", StringComparison.OrdinalIgnoreCase);
    }

    static bool HasPercentEncoding(string value)
    {
        for (int i = 0; i + 2 < value.Length; i++)
            if (value[i] == '%' && Uri.IsHexDigit(value[i + 1]) && Uri.IsHexDigit(value[i + 2]))
                return true;
        return false;
    }

    internal static bool TryNormalizeUri(string? rawUri, out Uri uri, out string normalizedPath)
    {
        uri = null!;
        normalizedPath = "";
        if (string.IsNullOrEmpty(rawUri)) return false;
        int stop = rawUri.IndexOfAny(['?', '#']);
        ReadOnlySpan<char> beforeQuery = stop >= 0 ? rawUri.AsSpan(0, stop) : rawUri.AsSpan();
        foreach (char c in beforeQuery)
            if (c < 0x20 || c == 0x7f || c == '\\') return false;
        if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps || !parsed.IsDefaultPort || parsed.UserInfo.Length != 0 ||
            IsDisallowedHost(parsed.Host))
            return false;

        // Inspect raw path before Uri dot-segment collapse so traversal segments fail closed.
        int authorityEnd = rawUri.IndexOf("://", StringComparison.Ordinal);
        if (authorityEnd < 0) return false;
        int pathStart = rawUri.IndexOf('/', authorityEnd + 3);
        string rawPath = pathStart >= 0 && (stop < 0 || pathStart < stop)
            ? (stop >= 0 ? rawUri[pathStart..stop] : rawUri[pathStart..])
            : "/";
        string decoded = rawPath;
        for (int pass = 0; pass < 4; pass++)
        {
            string next;
            try { next = Uri.UnescapeDataString(decoded); }
            catch (UriFormatException) { return false; }
            if (next == decoded) break;
            decoded = next;
        }
        if (HasPercentEncoding(decoded)) return false;
        foreach (char c in decoded)
            if (c < 0x20 || c == 0x7f || c == '\\') return false;

        var parts = decoded.Split('/');
        var clean = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part is "." or "..") return false;
            if (part.Length > 0) clean.Add(part.ToLowerInvariant());
        }
        uri = parsed;
        normalizedPath = "/" + string.Join('/', clean);
        return true;
    }

    internal static bool AllowRequest(
        string? rawUri,
        string method,
        CoreWebView2WebResourceRequestSourceKinds sourceKind,
        byte[]? expectedBody,
        ReadOnlySpan<byte> actualBody,
        out bool consumedOrder)
    {
        consumedOrder = false;
        if (!TryNormalizeUri(rawUri, out var uri, out var path)) return false;
        bool isExactHost = uri.Host.Equals("zilkroad.com", StringComparison.OrdinalIgnoreCase);
        bool isZilkRoad = isExactHost || uri.Host.EndsWith(".zilkroad.com", StringComparison.OrdinalIgnoreCase);
        if (!isZilkRoad) return true;

        if (path == "/api/market" || path.StartsWith("/api/market/", StringComparison.Ordinal))
        {
            if (!isExactHost || sourceKind != CoreWebView2WebResourceRequestSourceKinds.Document)
                return false;
            if (method == "GET") return true;
            if (method == "POST" && path == "/api/market/orders" && uri.Query.Length == 0 &&
                expectedBody != null && actualBody.SequenceEqual(expectedBody))
            {
                consumedOrder = true;
                return true;
            }
            return false;
        }
        return true;
    }

    static byte[]? ReadBody(Stream? content, int maxBytes)
    {
        if (content == null) return null;
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(4096, maxBytes + 1)];
        int read;
        while ((read = content.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > maxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    internal async Task StartAsync()
    {
        var env = await CoreWebView2Environment.CreateAsync(null, profile.FullName);
        var options = env.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        await view.EnsureCoreWebView2Async(env, options);
        closed.Token.ThrowIfCancellationRequested();
        browser = view.CoreWebView2;
        var settings = browser.Settings;
        settings.AreHostObjectsAllowed = settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = settings.AreDefaultContextMenusEnabled = false;
        settings.IsPasswordAutosaveEnabled = settings.IsGeneralAutofillEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = settings.IsBuiltInErrorPageEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = settings.IsStatusBarEnabled = false;
        browser.NewWindowRequested += (_, e) => e.Handled = true;
        browser.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        browser.DownloadStarting += (_, e) => e.Cancel = true;
        browser.NavigationStarting += (_, e) => e.Cancel = busy || !Allowed(e.Uri);
        browser.FrameNavigationStarting += (_, e) => e.Cancel = true;
        browser.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        browser.WebResourceRequested += (_, e) =>
        {
            byte[]? expected = expectedOrderBody;
            byte[]? body = null;
            if (expected != null && e.Request.Method == "POST" &&
                TryNormalizeUri(e.Request.Uri, out var parsed, out var normalized) &&
                parsed.Host.Equals("zilkroad.com", StringComparison.OrdinalIgnoreCase) &&
                normalized == "/api/market/orders")
            {
                body = ReadBody(e.Request.Content, expected.Length);
                if (body != null && body.AsSpan().SequenceEqual(expected))
                {
                    if (e.Request.Content is { CanSeek: true } seekable) seekable.Position = 0;
                    else e.Request.Content = new MemoryStream(expected, writable: false);
                }
            }
            if (AllowRequest(e.Request.Uri, e.Request.Method, e.RequestedSourceKind, expected,
                body ?? ReadOnlySpan<byte>.Empty, out bool consumed))
            {
                if (consumed) expectedOrderBody = null;
                return;
            }
            e.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", "");
        };
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.NavigationCompleted += (_, e) => ready.TrySetResult(e.IsSuccess && Allowed(browser.Source));
        browser.Navigate(Start);
        if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(35), closed.Token)) throw new IOException();
    }

    internal Task<JsonElement> Account() => Request("/me");
    internal Task<JsonElement> Item(Listing listing) => Request(FormattableString.Invariant($"/snarks/{listing.Item}"));
    internal Task<JsonElement> Open(Listing listing, Buyer buyer) =>
        Request("/market/orders", new { listingId = listing.Id, buyerAddress = buyer.Address });
    internal Task<JsonElement> Read(Order order) => Request("/market/orders/" + Uri.EscapeDataString(order.Code));

    async Task<JsonElement> Request(string path, object? payload = null)
    {
        if (busy || browser == null || !Allowed(browser.Source)) throw new IOException();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(18));
        var token = limit.Token;
        string url = Origin + "/api" + path;
        string method = payload == null ? "GET" : "POST";
        string? bodyText = payload == null ? null : JsonSerializer.Serialize(payload);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool received = false;
        async void Receive(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
        {
            try
            {
                if (received || args.Request.Uri != url || args.Request.Method != method) return;
                received = true;
                if (args.Response.StatusCode is < 200 or >= 300 || !Allowed(browser.Source) ||
                    !args.Response.Headers.GetHeader("Content-Type").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException();
                using var stream = await args.Response.GetContentAsync();
                using var buffer = new MemoryStream();
                byte[] chunk = new byte[16384];
                while (await stream.ReadAsync(chunk, token) is int count && count != 0)
                {
                    if (buffer.Length + count > 1048576) throw new InvalidDataException();
                    buffer.Write(chunk, 0, count);
                }
                using var doc = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
                    new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 24 });
                reply.TrySetResult(doc.RootElement.Clone());
            }
            catch (Exception) { reply.TrySetException(new IOException()); }
        }

        busy = true;
        expectedOrderBody = bodyText == null ? null : Encoding.UTF8.GetBytes(bodyText);
        browser.WebResourceResponseReceived += Receive;
        try
        {
            var options = JsonSerializer.Serialize(new
            {
                method, credentials = "same-origin", cache = "no-store", redirect = "error", mode = "same-origin",
                headers = bodyText == null ? null : new Dictionary<string, string> { ["Content-Type"] = "application/json" },
                body = bodyText
            }, new JsonSerializerOptions {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            });
            // Consume the browser response too. Leaving its body unread can stall
            // GetContentAsync even after the response headers have arrived.
            await browser.ExecuteScriptAsync("void fetch(" + JsonSerializer.Serialize(url) + "," + options + ").then(r => r.arrayBuffer()).catch(() => {})")
                .WaitAsync(token);
            return await reply.Task.WaitAsync(token);
        }
        finally
        {
            expectedOrderBody = null;
            busy = false;
            if (!closed.IsCancellationRequested) browser.WebResourceResponseReceived -= Receive;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        closed.Cancel();
        view.Dispose();
        closed.Dispose();
        // The runtime can keep files open briefly after the last control closes.
        if (profile.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !profile.Name.StartsWith("zec-checkout-", StringComparison.Ordinal)) return;
        for (int i = 0; i < 12; i++)
        {
            try { profile.Delete(true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(80); }
        }
    }
}
