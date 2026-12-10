using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HtmlAgilityPack;
using Newtonsoft.Json.Linq;
using RestSharp;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:" + (Environment.GetEnvironmentVariable("PORT") ?? "8080"));
var app = builder.Build();
var gate = new SemaphoreSlim(1, 1);
app.MapGet("/", () => Results.Json(new { service = "OzonResearch connectivity probe", status = "ready", client = "RestSharp 114.1.0" }));
app.MapGet("/health", () => Results.Ok());
app.MapPost("/test", async (HttpRequest req, CancellationToken ct) => {
    var key = Environment.GetEnvironmentVariable("PROBE_KEY");
    var supplied = req.Headers["X-Probe-Key"].ToString();
    if (string.IsNullOrEmpty(key) || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(supplied))) return Results.Unauthorized();
    if (!await gate.WaitAsync(0, ct)) return Results.StatusCode(409);
    try { return Results.Json(await RunProbe(ct)); }
    finally { gate.Release(); }
});
await app.StartAsync();
if (Environment.GetEnvironmentVariable("PROBE_ON_START") == "1") {
    await gate.WaitAsync();
    try { await RunProbe(app.Lifetime.ApplicationStopping); }
    catch (Exception ex) { Console.WriteLine("PROBE_ERROR " + ex.GetType().Name); }
    finally { gate.Release(); }
}
await app.WaitForShutdownAsync();

static async Task<object> RunProbe(CancellationToken ct) {
    const string baseUrl = "https://www.ozon.ru";
    const string apiPath = "/api/entrypoint-api.bx/page/json/v2";
    const string page = "/highlight/tovary-iz-turtsii-935137/?__rr=1&abt_att=1&layout_container=default&layout_page_index=8&page=8&paginator_token=3635012&search_page_state=ciwaJ-TXXX6MZuUhtFdDLgcY3pF5oMltXWSTilziRKjeu100djjeo3MHAzk4Bm8g6D0XV5aWhlyX1QfOSPMygUoVgKqtxziLkMZH8k-NnOjHtjpO5FSJzQDGj8pKECBq23I_wqo%3D&start_page_id=3c409172096ee83c8adf7c86e022583c";
    var endpoint = new Uri(baseUrl + apiPath + "?url=" + Uri.EscapeDataString(page));
    var results = new List<object>();
    var runId = Guid.NewGuid().ToString("N");
    void Record(object row) {
        results.Add(row);
        Console.WriteLine("PROBE_STEP " + JsonSerializer.Serialize(new { runId, row }));
    }
    async Task<RestResponse?> Check(string target, string mode, Uri url, Method method, CookieContainer? jar) {
        try {
            var options = new RestClientOptions(url.GetLeftPart(UriPartial.Authority)) {
                UserAgent = target == "Ozon" ? "Mozilla/5.0 ^(Windows NT 10.0; Win64; x64^) AppleWebKit/537.36 ^(KHTML, like Gecko^) Chrome/157.0.0.0 Safari/537.36" : "Mozilla/5.0",
                Timeout = TimeSpan.FromSeconds(15),
                FollowRedirects = false,
                CookieContainer = jar
            };
            using var client = new RestClient(options);
            var request = new RestRequest(url.PathAndQuery, method) { Version = HttpVersion.Version20 };
            if (target == "Ozon") {
                request.AddHeader("accept", "application/json");
                request.AddHeader("accept-language", "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
                if (method == Method.Post) request.AddHeader("content-type", "application/json");
            }
            var response = await client.ExecuteAsync(request, ct);
            int? productCount = null;
            object? sample = null;
            string? parseError = null;
            if ((int)response.StatusCode == 200 && !IsBlocked(response)) {
                try {
                    if (target == "Akakce") (productCount, sample) = ParseAkakce(response.Content ?? "");
                    else productCount = CountOzon(response.Content ?? "");
                } catch (Exception ex) { parseError = ex.GetType().Name; }
            }
            Record(new { target, mode, method = method.ToString(), status = (int)response.StatusCode,
                requestedVersion = request.Version.ToString(), location = SafeLocation(Header(response, "Location"), url),
                setCookie = Header(response, "Set-Cookie") != null,
                contentType = response.ContentType, httpVersion = response.Version?.ToString(),
                cookiesEnabled = jar != null, storedCookieCount = jar?.Count,
                productCount, sample, parseError, blocked = IsBlocked(response),
                responseStatus = response.ResponseStatus.ToString(), error = response.ErrorException?.GetType().Name });
            return response;
        } catch (Exception ex) {
            Record(new { target, mode, error = ex.GetType().Name });
            return null;
        }
    }
    var first = await Check("Ozon", "http2-no-cookie-no-redirect", endpoint, Method.Post, null);
    // A possible challenge or access denial ends Ozon diagnostics. Never replay a challenge.
    if (first == null || IsBlocked(first) || IsUncertainRedirect(first, endpoint) || (int)first.StatusCode == 0) {
        Record(new { target = "Ozon", mode = "cookie-container", skipped = "Initial response is blocked, uncertain or unavailable" });
        Record(new { target = "Ozon", mode = "normal-redirect", skipped = "No confirmed ordinary redirect to follow" });
    } else {
        await Task.Delay(2000, ct);
        var jar = new CookieContainer();
        var session = await Check("Ozon", "http2-cookie-container", endpoint, Method.Post, jar);
        if (session != null && !IsBlocked(session) && !IsUncertainRedirect(session, endpoint)
            && IsRedirect(session) && Uri.TryCreate(endpoint, Header(session, "Location"), out var next)
            && next != endpoint && next.Scheme == "https" && next.Host == endpoint.Host && next.Port == endpoint.Port) {
            // One ordinary redirect only; never automatically follow an unexamined chain.
            await Task.Delay(2000, ct);
            var nextMethod = (int)session.StatusCode is 301 or 302 or 303 ? Method.Get : Method.Post;
            await Check("Ozon", "http2-normal-redirect-one-hop", next, nextMethod, jar);
        } else Record(new { target = "Ozon", mode = "normal-redirect", skipped = "No confirmed ordinary redirect to follow" });
    }
    await Check("Akakce", "http2-product-data", new Uri("https://www.akakce.com/arama/?q=" + Uri.EscapeDataString("Mustela Cold Cream Stick 9.2")), Method.Get, null);
    var result = new { runId, steps = results };
    Console.WriteLine("PROBE_RESULT " + JsonSerializer.Serialize(result));
    return result;
}

static string? Header(RestResponse r, string name) => r.Headers?.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
static bool IsRedirect(RestResponse r) => (int)r.StatusCode is 301 or 302 or 303 or 307 or 308;
static bool IsBlocked(RestResponse r) {
    if ((int)r.StatusCode is 401 or 403 or 407 or 429 or 451 or 503) return true;
    var body = r.Content ?? "";
    if ((r.ContentType ?? "").Contains("html", StringComparison.OrdinalIgnoreCase) || body.TrimStart().StartsWith("<")) {
        var doc = new HtmlDocument();
        doc.LoadHtml(body);
        var title = doc.DocumentNode.SelectSingleNode("//title")?.InnerText ?? "";
        return new[] { "captcha", "access denied", "verify", "challenge", "just a moment", "доступ ограничен", "подтвердите", "проверка", "robot" }.Any(x => title.Contains(x, StringComparison.OrdinalIgnoreCase))
            || doc.DocumentNode.SelectSingleNode("//form[contains(@action,'captcha') or contains(@action,'challenge')]") != null;
    }
    return false;
}
static bool IsUncertainRedirect(RestResponse r, Uri original) {
    if (!IsRedirect(r)) return false;
    if (!Uri.TryCreate(original, Header(r, "Location"), out var dest) || dest.Scheme != "https" || dest.Host != original.Host || dest.Port != original.Port || dest == original) return true;
    // __rr on the outer redirect, unlike a nested catalog URL, may indicate a verification flow.
    var markers = new[] { "captcha", "challenge", "verify", "security", "login", "auth", "__rr", "antibot", "blocked" };
    return markers.Any(x => (dest.AbsolutePath + "?" + string.Join("&", dest.Query.TrimStart('?').Split('&').Select(y => y.Split('=')[0]))).Contains(x, StringComparison.OrdinalIgnoreCase));
}
static string? SafeLocation(string? raw, Uri original) {
    if (string.IsNullOrEmpty(raw)) return null;
    if (!Uri.TryCreate(original, raw, out var uri)) return "[unparseable location]";
    // Log the destination and query names; omit opaque query values and any credentials.
    var query = string.Join("&", uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(part => {
        var pair = part.Split('=', 2);
        return pair[0] + "=" + (pair[0] == "__rr" && pair.Length == 2 && int.TryParse(pair[1], out _) ? pair[1] : "[redacted]");
    }));
    return uri.GetLeftPart(UriPartial.Path) + (query.Length == 0 ? "" : "?" + query);
}
static (int?, object?) ParseAkakce(string html) {
    var doc = new HtmlDocument();
    doc.LoadHtml(html);
    var node = doc.DocumentNode.SelectSingleNode("//astro-island[contains(@component-url,'SearchWrapper')]") ?? throw new InvalidDataException("SearchWrapper missing");
    var props = JObject.Parse(HtmlEntity.DeEntitize(node.GetAttributeValue("props", "")));
    var decoded = DecodeAstro(new JArray(0, props));
    var products = decoded.SelectToken("searchData.productList.products") as JArray ?? throw new InvalidDataException("Products missing");
    var valid = products.Select(x => new { code = x.Value<long?>("code") ?? 0, name = x.Value<string>("name"), price = x.Value<decimal?>("price") ?? 0 })
        .Where(x => x.code > 0 && x.price > 0 && !string.IsNullOrWhiteSpace(x.name)).OrderBy(x => x.price).ToList();
    return (valid.Count, valid.FirstOrDefault());
}
static JToken DecodeAstro(JToken token) {
    if (token is not JArray arr || arr.Count != 2) return token.DeepClone();
    int type = arr[0]!.Value<int>();
    var value = arr[1]!;
    if (type == 0 && value is JObject obj) {
        var result = new JObject();
        foreach (var p in obj.Properties()) result[p.Name] = DecodeAstro(p.Value);
        return result;
    }
    if (type == 1 && value is JArray array) return new JArray(array.Select(DecodeAstro));
    return value.DeepClone();
}
static int CountOzon(string body) {
    var widgets = JObject.Parse(body)["widgetStates"] as JObject ?? throw new InvalidDataException("Widgets missing");
    return widgets.Properties().Where(p => p.Name.StartsWith("tileGridDesktop", StringComparison.OrdinalIgnoreCase))
        .SelectMany(p => JObject.Parse(p.Value.ToString())["items"] as JArray ?? new JArray())
        .Count(item => long.TryParse((item["sku"] ?? item["id"])?.ToString(), out var sku) && sku > 0
            && item["mainState"] is JArray states && states.Any(s => s.Value<string>("id") == "name" && !string.IsNullOrWhiteSpace(s.SelectToken("textDS.text")?.ToString()))
            && states.Any(s => s.Value<string>("type") == "priceV2"));
}
