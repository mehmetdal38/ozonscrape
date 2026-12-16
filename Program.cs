using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
// Local-only fixture, active only during the opt-in startup diagnostic.
if (Environment.GetEnvironmentVariable("PROBE_ON_START") == "1") {
    app.MapGet("/_probe/redirect", (HttpContext context) => {
        if (context.Connection.RemoteIpAddress is not IPAddress ip || !IPAddress.IsLoopback(ip)) return Results.NotFound();
        context.Response.Cookies.Append("probe_demo", "synthetic", new CookieOptions { HttpOnly = true, Path = "/", SameSite = SameSiteMode.Lax });
        Console.WriteLine("REDIRECT_FIXTURE status=307 setCookie=true");
        return Results.Redirect("/_probe/destination", permanent: false, preserveMethod: true);
    });
    app.MapGet("/_probe/destination", (HttpContext context) => {
        if (context.Connection.RemoteIpAddress is not IPAddress ip || !IPAddress.IsLoopback(ip)) return Results.NotFound();
        bool received = context.Request.Cookies.TryGetValue("probe_demo", out var value) && value == "synthetic";
        Console.WriteLine("REDIRECT_FIXTURE destination=200 cookieReceived=" + received);
        return Results.Json(new { cookieReceived = received, method = context.Request.Method });
    });
}
MapAkakce(app);
var batchQueue = AkakceBatchQueue.Register(app);
await app.StartAsync();
var batchWorker = batchQueue.RunAsync(app.Lifetime.ApplicationStopping);
var researchWorker = RunResearchWorker(app.Lifetime.ApplicationStopping);
var collectionWorker = RunCollectionWorker(app.Lifetime.ApplicationStopping);
if (Environment.GetEnvironmentVariable("PROBE_ON_START") == "1") {
    await gate.WaitAsync();
    try { await RunProbe(app.Lifetime.ApplicationStopping); }
    catch (Exception ex) { Console.WriteLine("PROBE_ERROR " + ex.GetType().Name); }
    finally { gate.Release(); }
}
if (Environment.GetEnvironmentVariable("PROBE_PROXY_ON_START") == "1") {
    try { await RunProxyMatrix(app.Lifetime.ApplicationStopping); }
    catch (Exception ex) { Console.WriteLine("PROXY_TEST_ERROR " + ex.GetType().Name); }
}
await app.WaitForShutdownAsync();
await Task.WhenAll(researchWorker, collectionWorker, batchWorker);

static async Task<object> RunProbe(CancellationToken ct) {
    const string baseUrl = "https://www.ozon.ru";
    const string apiPath = "/api/entrypoint-api.bx/page/json/v2";
    const string page = "/highlight/tovary-iz-turtsii-935137/?__rr=1&abt_att=1&category=6500&layout_container=default&layout_page_index=8&page=8&paginator_token=3635012&search_page_state=ciwaJ-TXXX6MZuUhtFdDLgcY3pF5oMltXWSTilziRKjeu100djjeo3MHAzk4Bm8g6D0XV5aWhlyX1QfOSPMygUoVgKqtxziLkMZH8k-NnOjHtjpO5FSJzQDGj8pKECBq23I_wqo%3D&start_page_id=3c409172096ee83c8adf7c86e022583c";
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
                FollowRedirects = true,
                MaxRedirects = 1,
                CookieContainer = jar
            };
            using var client = new RestClient(options);
            var request = new RestRequest(url.PathAndQuery, method) { Version = HttpVersion.Version20 };
            if (target == "Ozon") {
                request.AddHeader("accept", "application/json");
                request.AddHeader("accept-language", "tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
                request.AddHeader("content-type", "application/json");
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
                followRedirects = true, maxRedirects = 1, requestedVersion = request.Version.ToString(), location = SafeLocation(Header(response, "Location"), url),
                setCookie = Header(response, "Set-Cookie") != null,
                contentType = response.ContentType, httpVersion = response.Version?.ToString(),
                explicitCookieContainer = jar != null, storedCookieCount = jar?.Count, applicableCookieCount = jar?.GetCookies(url).Count,
                productCount, sample, parseError, blocked = IsBlocked(response),
                responseStatus = response.ResponseStatus.ToString(), error = response.ErrorException?.GetType().Name });
            return response;
        } catch (Exception ex) {
            Record(new { target, mode, error = ex.GetType().Name });
            return null;
        }
    }
    await Check("Ozon", "http2-get-default-cookie-handling-one-redirect", endpoint, Method.Get, null);
    // Single bounded standard redirect diagnostic; no retries, no externally supplied credentials.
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
        return pair[0];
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

static async Task RunRedirectFixture(CancellationToken ct) {
    var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
    foreach (bool follow in new[] { false, true }) {
        var jar = new CookieContainer();
        var options = new RestClientOptions("http://127.0.0.1:" + port) {
            FollowRedirects = follow, CookieContainer = jar, Timeout = TimeSpan.FromSeconds(10)
        };
        using var client = new RestClient(options);
        var response = await client.ExecuteAsync(new RestRequest("/_probe/redirect", Method.Get) { Version = HttpVersion.Version11 }, ct);
        bool? cookieReceived = null;
        if ((int)response.StatusCode == 200) cookieReceived = JObject.Parse(response.Content ?? "{}").Value<bool?>("cookieReceived");
        Console.WriteLine("REDIRECT_TEST " + JsonSerializer.Serialize(new {
            target = "local-fixture", followRedirects = follow, status = (int)response.StatusCode,
            location = Header(response, "Location"), httpVersion = response.Version?.ToString(),
            storedCookieCount = jar.Count, cookieReceived, error = response.ErrorException?.GetType().Name
        }));
    }
}

static async Task RunProxyConnectivity(CancellationToken ct) {
    const string endpoint = "https://api.ipify.org?format=json";
    var address = Environment.GetEnvironmentVariable("PROBE_PROXY_ADDRESS");
    var user = Environment.GetEnvironmentVariable("PROBE_PROXY_USER");
    var password = Environment.GetEnvironmentVariable("PROBE_PROXY_PASSWORD");
    if (!Uri.TryCreate(address, UriKind.Absolute, out var proxyUri) || proxyUri.Scheme != "http" || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password)) {
        Console.WriteLine("PROXY_TEST_ERROR missing_or_invalid_configuration");
        return;
    }
    foreach (bool useProxy in new[] { false, true }) {
        try {
            using var handler = new HttpClientHandler { UseProxy = useProxy, AllowAutoRedirect = false, UseCookies = false };
            if (useProxy) handler.Proxy = new WebProxy(proxyUri) { Credentials = new NetworkCredential(user, password) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
            using var response = await client.GetAsync(endpoint, ct);
            string? ip = null;
            if (response.IsSuccessStatusCode) {
                var body = await response.Content.ReadAsStringAsync(ct);
                var candidate = JObject.Parse(body).Value<string>("ip");
                if (IPAddress.TryParse(candidate, out var parsed)) ip = parsed.ToString();
            }
            Console.WriteLine("PROXY_TEST " + JsonSerializer.Serialize(new {
                target = "api.ipify.org", useProxy, status = (int)response.StatusCode, ip, httpVersion = response.Version.ToString()
            }));
        } catch (HttpRequestException ex) {
            Console.WriteLine("PROXY_TEST " + JsonSerializer.Serialize(new { target = "api.ipify.org", useProxy, status = (int?)ex.StatusCode, error = ex.GetType().Name, requestError = ex.HttpRequestError.ToString(), innerError = ex.InnerException?.GetType().Name }));
        } catch (Exception ex) {
            Console.WriteLine("PROXY_TEST " + JsonSerializer.Serialize(new { target = "api.ipify.org", useProxy, error = ex.GetType().Name }));
        }
    }
}

static async Task RunProxyMatrix(CancellationToken ct) {
    const string host = "https://httpbingo.org";
    var address = Environment.GetEnvironmentVariable("PROBE_PROXY_ADDRESS");
    var user = Environment.GetEnvironmentVariable("PROBE_PROXY_USER");
    var password = Environment.GetEnvironmentVariable("PROBE_PROXY_PASSWORD");
    if (!Uri.TryCreate(address, UriKind.Absolute, out var proxyUri) || proxyUri.Scheme != "http" || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password)) {
        Console.WriteLine("PROXY_MATRIX_ERROR missing_or_invalid_configuration");
        return;
    }
    int count = 0;
    async Task<bool> Test(string kind, string path, Method method, Version version, bool jarEnabled, bool follow) {
        try {
            var jar = jarEnabled ? new CookieContainer() : null;
            var options = new RestClientOptions(kind == "ozon" ? "https://www.ozon.ru" : host) {
                UserAgent = kind == "ozon" ? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/137.0.0.0 Safari/537.36" : null,
                Proxy = new WebProxy(proxyUri) { Credentials = new NetworkCredential(user, password) },
                CookieContainer = jar, FollowRedirects = follow, MaxRedirects = 1, Timeout = TimeSpan.FromSeconds(12)
            };
            using var client = new RestClient(options);
            var request = new RestRequest(path, method) { Version = version };
            if (kind == "ozon") { request.AddHeader("accept", "application/json"); request.AddHeader("accept-language", "tr-TR,tr;q=0.9"); }
            if (method == Method.Post) request.AddJsonBody(new { diagnostic = "synthetic" });
            var response = await client.ExecuteAsync(request, ct);
            var status = (int)response.StatusCode;
            string? echoedMethod = null;
            bool? cookieReceived = null;
            if (status == 200) {
                try {
                    var doc = JObject.Parse(response.Content ?? "{}");
                    echoedMethod = doc.Value<string>("method");
                    if (kind == "cookie") cookieReceived = doc.Value<string>("probe_demo") == "synthetic" || doc.SelectToken("cookies.probe_demo")?.ToString() == "synthetic";
                } catch (Newtonsoft.Json.JsonException) {}
            }
            count++;
            Console.WriteLine("PROXY_MATRIX " + JsonSerializer.Serialize(new {
                kind, method = method.ToString(), requestedVersion = version.ToString(),
                actualVersion = response.Version?.ToString(), jarEnabled, follow, status,
                storedCookieCount = jar?.Count, setCookie = Header(response, "Set-Cookie") != null,
                echoedMethod, cookieReceived, error = response.ErrorException?.GetType().Name
            }));
            return status != 0 && status != 401 && status != 403 && status != 407 && status != 429 && status != 503;
        } catch (Exception ex) {
            count++;
            Console.WriteLine("PROXY_MATRIX " + JsonSerializer.Serialize(new { kind, method = method.ToString(), requestedVersion = version.ToString(), jarEnabled, follow, error = ex.GetType().Name }));
            return false;
        }
    }
    if (Environment.GetEnvironmentVariable("PROBE_MATRIX_TARGET") == "ozon") {
        const string ozonPage = "/highlight/tovary-iz-turtsii-935137/?layout_container=default&page=8";
        foreach (var version in new[] { HttpVersion.Version11, HttpVersion.Version20 })
            foreach (var jar in new[] { false, true })
                foreach (var follow in new[] { false, true })
                    await Test("ozon", "https://www.ozon.ru/api/entrypoint-api.bx/page/json/v2?url=" + Uri.EscapeDataString(ozonPage), Method.Get, version, jar, follow);
        goto Finished;
    }
    foreach (var version in new[] { HttpVersion.Version11, HttpVersion.Version20 }) {
        foreach (var method in new[] { Method.Get, Method.Post }) {
            if (!await Test("direct", "/anything", method, version, false, false)) goto Finished;
        }
        foreach (var follow in new[] { false, true }) {
            if (!await Test("redirect307", "/redirect-to?url=%2Fanything&status_code=307", Method.Get, version, false, follow)) goto Finished;
        }
        foreach (var jar in new[] { false, true }) {
            foreach (var follow in new[] { false, true }) {
                if (!await Test("cookie", "/cookies/set?probe_demo=synthetic", Method.Get, version, jar, follow)) goto Finished;
            }
        }
    }
    Finished:
    Console.WriteLine("PROXY_MATRIX_COMPLETE " + JsonSerializer.Serialize(new { count, planned = 16 }));
}


static void MapAkakce(WebApplication app) {
    var gate = new SemaphoreSlim(1, 1);
    var nextAllowed = DateTimeOffset.MinValue;
    const int baseIntervalSeconds = 10;
    double intervalSeconds = baseIntervalSeconds;
    string? robots = null;
    var robotsUntil = DateTimeOffset.MinValue;
    var client = new HttpClient(new HttpClientHandler {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(25) };
    client.DefaultRequestHeaders.UserAgent.ParseAdd("OzonResearch/1.0");
    bool IsAuthorized(HttpContext ctx, bool product = false) {
        var key = Environment.GetEnvironmentVariable(product ? "AKAKCE_PRODUCT_KEY" : "AKAKCE_SERVICE_KEY");
        var given = ctx.Request.Headers[product ? "X-Product-Key" : "X-Research-Key"].ToString();
        return !string.IsNullOrEmpty(key) && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(given));
    }
    bool AccessAllowed() => Environment.GetEnvironmentVariable("AKAKCE_ACCESS_AUTHORIZED") == "1";
    app.MapGet("/akakce/status", (HttpContext ctx) => {
        if (!IsAuthorized(ctx)) return Results.Unauthorized();
        return Results.Json(new { service = "akakce", authorized = AccessAllowed(), minIntervalSeconds = intervalSeconds, direct = true });
    });
    // The product reader uses a separate, opt-in key and the same authorized request gate.
    app.MapGet("/akakce/search", (HttpContext ctx, string? q, CancellationToken ct) => ReadAkakce(ctx, q, null, false, ct));
    app.MapGet("/akakce/product", (HttpContext ctx, string? url, CancellationToken ct) => ReadAkakce(ctx, null, url, true, ct));

    async Task<IResult> ReadAkakce(HttpContext ctx, string? q, string? url, bool product, CancellationToken ct) {
        if (!IsAuthorized(ctx, product)) return Results.Unauthorized();
        if (!AccessAllowed()) return Results.Json(new { error = "AKAKCE_ACCESS_AUTHORIZATION_REQUIRED" }, statusCode: 403);
        string path;
        if (product) {
            if (string.IsNullOrWhiteSpace(url) || url.Length > 2048 ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                (uri.Host != "www.akakce.com" && uri.Host != "akakce.com") ||
                !Regex.IsMatch(uri.AbsolutePath, @"^/[^/]+/[^/]+,\d+\.html$", RegexOptions.IgnoreCase))
                return Results.BadRequest(new { error = "INVALID_AKAKCE_PRODUCT_URL" });
            // Constrain outbound requests to the fixed trusted host; ignore tracking queries/fragments.
            path = uri.AbsolutePath;
        } else {
            if (string.IsNullOrWhiteSpace(q) || q.Length > 200) return Results.BadRequest(new { error = "Invalid query" });
            path = "/arama/?q=" + Uri.EscapeDataString(q.Trim());
        }
        if (!await gate.WaitAsync(0, ct)) {
            ctx.Response.Headers["Retry-After"] = Math.Ceiling(intervalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.StatusCode(429);
        }
        try {
            if (nextAllowed > DateTimeOffset.UtcNow) {
                ctx.Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling((nextAllowed-DateTimeOffset.UtcNow).TotalSeconds)).ToString();
                return Results.StatusCode(429);
            }
            if (robots == null || DateTimeOffset.UtcNow >= robotsUntil) {
                using var rr = await client.GetAsync("https://www.akakce.com/robots.txt", ct);
                if (!rr.IsSuccessStatusCode) {
                    nextAllowed = DateTimeOffset.UtcNow.AddHours(24);
                    return Results.Json(new { error = "ROBOTS_UNAVAILABLE" }, statusCode: 503);
                }
                robots = await rr.Content.ReadAsStringAsync(ct);
                // Honor any declared crawl-delay conservatively, even if another agent group declares it.
                intervalSeconds = baseIntervalSeconds;
                foreach (var line in robots.Split('\n')) {
                    var parts = line.Split('#',2)[0].Split(':',2);
                    if (parts.Length == 2 && parts[0].Trim().Equals("crawl-delay",StringComparison.OrdinalIgnoreCase)
                        && double.TryParse(parts[1].Trim(),System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var seconds)
                        && double.IsFinite(seconds) && seconds > intervalSeconds) intervalSeconds = seconds;
                }
                if (intervalSeconds > 86400) {
                    nextAllowed = DateTimeOffset.UtcNow.AddHours(24);
                    return Results.Json(new { error = "CRAWL_DELAY_REQUIRES_REVIEW" }, statusCode: 403);
                }
                robotsUntil = DateTimeOffset.UtcNow.AddHours(24);
            }
            if (!AkakceRobotsAllowed(robots, path)) {
                nextAllowed = DateTimeOffset.UtcNow.AddHours(24);
                return Results.Json(new { error = "ROBOTS_DISALLOWED" }, statusCode: 403);
            }
            nextAllowed = DateTimeOffset.UtcNow.AddSeconds(intervalSeconds);
            using var response = await client.GetAsync("https://www.akakce.com" + path,
                product ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
            int status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode) {
                if (status == 429) {
                    var retry = response.Headers.RetryAfter;
                    var delay = retry?.Delta ?? (retry?.Date is DateTimeOffset date ? date-DateTimeOffset.UtcNow : TimeSpan.FromMinutes(15));
                    nextAllowed = DateTimeOffset.UtcNow.AddSeconds(Math.Max(Math.Max(60,intervalSeconds),delay.TotalSeconds));
                    ctx.Response.Headers["Retry-After"] = Math.Ceiling(Math.Max(Math.Max(60,intervalSeconds),delay.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                } else if (status is 401 or 403 or 451 || status is >=300 and <400) {
                    nextAllowed = DateTimeOffset.UtcNow.AddHours(24);
                    ctx.Response.Headers["Retry-After"] = "86400";
                }
                return Results.Json(new { error = "Akakce HTTP " + status }, statusCode: status is >=400 and <=599 ? status : 503);
            }
            if (product) {
                if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                    return Results.Json(new { error = "PRODUCT_HTML_EXPECTED" }, statusCode: 502);
                using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bodyDeadline.CancelAfter(TimeSpan.FromSeconds(25));
                await response.Content.LoadIntoBufferAsync(8L * 1024 * 1024, bodyDeadline.Token);
            }
            var html = await response.Content.ReadAsStringAsync(ct);
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var title = doc.DocumentNode.SelectSingleNode("//title")?.InnerText ?? "";
            if (new[]{"captcha","access denied","challenge","just a moment","verify","robot"}.Any(x=>title.Contains(x,StringComparison.OrdinalIgnoreCase)) ||
                (product && (title.Contains("attention required", StringComparison.OrdinalIgnoreCase) ||
                response.Headers.Contains("cf-mitigated")))) {
                nextAllowed = DateTimeOffset.UtcNow.AddHours(24);
                return Results.Json(new { error = "AKAKCE_ACCESS_CHALLENGE" }, statusCode:403);
            }
            if (product) {
                if (string.IsNullOrWhiteSpace(title)) return Results.Json(new { error = "PRODUCT_HTML_INVALID" }, statusCode: 502);
                ctx.Response.Headers["Cache-Control"] = "no-store";
                return Results.Json(new { status, url = "https://www.akakce.com" + path, title = HtmlEntity.DeEntitize(title), html });
            }
            var node = doc.DocumentNode.SelectSingleNode("//astro-island[contains(@component-url,'SearchWrapper')]");
            if (node == null) return Results.Json(new { error = "SEARCH_FORMAT_CHANGED" }, statusCode:502);
            var props = JObject.Parse(HtmlEntity.DeEntitize(node.GetAttributeValue("props","")));
            var decoded = DecodeAstro(new JArray(0,props));
            var products = decoded.SelectToken("searchData.productList.products") as JArray;
            if (products == null) {
                var searchData = decoded.SelectToken("searchData");
                var list = searchData?["productList"];
                // Only explicit empty-result evidence counts as an empty search.
                var visibleNodes=doc.DocumentNode.SelectNodes("//body//text()[not(ancestor::script) and not(ancestor::style) and not(ancestor::noscript) and not(ancestor::template)]");
                var visible=HtmlEntity.DeEntitize(string.Join(" ",visibleNodes?.Select(n=>n.InnerText)??Enumerable.Empty<string>()));
                visible=System.Text.RegularExpressions.Regex.Replace(visible,@"\s+"," ");
                var meta=searchData?["metadata"] as JObject;
                bool empty = list?.Type == JTokenType.Null && searchData is JObject &&
                    (searchData.Value<int?>("totalCount")==0 || searchData.Value<int?>("productCount")==0);
                empty = empty || System.Text.RegularExpressions.Regex.IsMatch(visible,@"(?:ürün bulunamadı|sonuç bulunamadı|sonuç bulunmamaktadır|aradığınız ürün bulunamadı|aramanıza uygun (?:ürün|sonuç) bulunamadı|aranan (?:ürün|kelime) bulunamadı|(?:ürün|sonuç) bulunamadı|(?:hiçbir|herhangi bir) (?:ürün|sonuç) bulunamadı|(?:ürün|sonuç) bulunmamıştır|(?:ürün|sonuç) bulunmadı|(?:ürün|sonuç) bulunmuyor|sonuç yok|0 sonuç bulundu)",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if(!empty&&meta!=null){
                    foreach(var key in new[]{"totalCount","productCount","resultCount","totalResults","totalProductCount"})
                        if(meta[key]?.Type==JTokenType.Integer&&meta.Value<long>(key)==0)empty=true;
                    foreach(var key in new[]{"noResults","noResult","isEmpty"})
                        if(meta[key]?.Type==JTokenType.Boolean&&meta.Value<bool>(key))empty=true;
                }
                if(empty) {
                    Console.WriteLine("AKAKCE_EXPLICIT_EMPTY");
                    return Results.Json(new { candidates=Array.Empty<object>(),count=0,minIntervalSeconds=intervalSeconds });
                }
                Console.WriteLine("AKAKCE_LIST_SHAPE "+(searchData is JObject obj?string.Join(",",obj.Properties().Select(x=>x.Name+":"+x.Value.Type)):"searchData missing"));
                Console.WriteLine("AKAKCE_METADATA_SHAPE "+(meta==null?"none":string.Join(",",meta.Properties().Take(25).Select(x=>x.Name+":"+x.Value.Type+(x.Value.Type==JTokenType.Integer||x.Value.Type==JTokenType.Boolean?"="+x.Value.ToString():"")))));
                var messages=System.Text.RegularExpressions.Regex.Matches(visible,@"[^.!?]{0,90}(?:bulunamad[ıi]|bulunma[dtm]|sonuç|sonuc|arama)[^.!?]{0,90}",System.Text.RegularExpressions.RegexOptions.IgnoreCase).Cast<System.Text.RegularExpressions.Match>().Select(m=>m.Value.Trim()).Where(v=>v.Length>0).Take(5);
                Console.WriteLine("AKAKCE_EMPTY_TEXT "+string.Join(" | ",messages));
                return Results.Json(new { error = "PRODUCT_LIST_MISSING" },statusCode:502);
            }
            string? SafeUrl(string? input, bool product) {
                if (string.IsNullOrWhiteSpace(input) || !Uri.TryCreate(new Uri("https://www.akakce.com"), input, out var u) || u.Scheme!="https") return null;
                if (product && u.Host!="www.akakce.com" && u.Host!="akakce.com") return null;
                return u.AbsoluteUri;
            }
            // Only use product-page links actually present in the response.
            var productLinks = new Dictionary<string,string>(StringComparer.Ordinal);
            string? DetailLink(string? raw,string? code=null) {
                var safe=SafeUrl(raw,true);
                if(safe==null||!Uri.TryCreate(safe,UriKind.Absolute,out var uri))return null;
                var m=System.Text.RegularExpressions.Regex.Match(uri.AbsolutePath,@",(\d+)\.html$",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if(!m.Success||(code!=null&&m.Groups[1].Value!=code))return null;
                return uri.GetLeftPart(UriPartial.Path);
            }
            foreach(var anchor in doc.DocumentNode.SelectNodes("//*[@href or @data-href]")?.AsEnumerable()??Enumerable.Empty<HtmlNode>()) {
                foreach(var attr in new[]{"href","data-href"}) {
                    var link=DetailLink(HtmlEntity.DeEntitize(anchor.GetAttributeValue(attr,"")));
                    if(link==null)continue;
                    var code=System.Text.RegularExpressions.Regex.Match(link,@",(\d+)\.html$",System.Text.RegularExpressions.RegexOptions.IgnoreCase).Groups[1].Value;
                    productLinks.TryAdd(code,link);
                }
            }
            string? FindDetail(JToken x) {
                var code=x.Value<long?>("code")?.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if(string.IsNullOrEmpty(code))return null;
                var direct=DetailLink(x.Value<string>("url"),code);
                if(direct!=null)return direct;
                if(x is JContainer container)foreach(var v in container.Descendants().OfType<JValue>()) {
                    if(v.Type!=JTokenType.String)continue;
                    direct=DetailLink(v.Value<string>(),code);
                    if(direct!=null)return direct;
                }
                return productLinks.TryGetValue(code,out var link)?link:null;
            }
            var found = products.Select(x=>new {
                code=x.Value<long?>("code")??0,
                name=x.Value<string>("name"),
                brand=x.Value<string>("mkName"),
                price=x.Value<decimal?>("price")??0,
                url=FindDetail(x),
                imageUrl=SafeUrl(x.Value<string>("imageUrl"),false)
            }).Where(x=>x.code>0&&x.price>0&&!string.IsNullOrWhiteSpace(x.name))
                .OrderByDescending(x=>x.url!=null).ThenBy(x=>x.price).Take(20).ToList();
            Console.WriteLine("AKAKCE_DETAIL_LINKS "+found.Count(x=>x.url!=null)+"/"+found.Count);
            return Results.Json(new { candidates=found, count=found.Count, minIntervalSeconds=intervalSeconds });
        } catch (OperationCanceledException) { return Results.Json(new { error="REQUEST_TIMEOUT" },statusCode:503); }
          catch (Exception ex) { Console.WriteLine((product ? "AKAKCE_PRODUCT_ERROR " : "AKAKCE_SEARCH_ERROR ")+ex.GetType().Name); return Results.Json(new { error=product ? "PRODUCT_READ_FAILED" : "SEARCH_FAILED" },statusCode:502); }
        finally { gate.Release(); }
    }
}
static bool AkakceRobotsAllowed(string robots, string path) {
    var groups = new List<(List<string> Agents,List<(bool Allow,string Pattern)> Rules)>();
    List<string>? agents = null;
    List<(bool Allow,string Pattern)>? rules = null;
    foreach (var raw in robots.Split('\n')) {
        var line = raw.Split('#',2)[0].Trim();
        var parts=line.Split(':',2);
        if(parts.Length!=2)continue;
        var k=parts[0].Trim().ToLowerInvariant();var v=parts[1].Trim();
        if(k=="user-agent"){
            if(agents==null||rules!.Count>0){agents=new();rules=new();groups.Add((agents,rules));}
            agents.Add(v);
        }else if((k=="allow"||k=="disallow")&&rules!=null&&v.Length>0)rules.Add((k=="allow",v));
    }
    const string agent="OzonResearch";
    int specificity=groups.SelectMany(g=>g.Agents).Where(a=>a!="*"&&agent.Contains(a,StringComparison.OrdinalIgnoreCase)).Select(a=>a.Length).DefaultIfEmpty(0).Max();
    var matches=groups.Where(g=>g.Agents.Any(a=>specificity==0?a=="*":a.Length==specificity&&agent.Contains(a,StringComparison.OrdinalIgnoreCase))).SelectMany(g=>g.Rules)
        .Where(r=>System.Text.RegularExpressions.Regex.IsMatch(path,"^"+System.Text.RegularExpressions.Regex.Escape(r.Pattern.TrimEnd('$')).Replace("\\*",".*")+(r.Pattern.EndsWith('$')?"$":"")))
        .OrderByDescending(r=>r.Pattern.Replace("*","").TrimEnd('$').Length).ThenByDescending(r=>r.Allow).ToList();
    return matches.Count==0||matches[0].Allow;
}


static async Task RunCollectionWorker(CancellationToken ct)
{
    var key=Environment.GetEnvironmentVariable("AKAKCE_SERVICE_KEY");
    if(string.IsNullOrWhiteSpace(key))return;
    using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){Timeout=TimeSpan.FromSeconds(100)};
    client.DefaultRequestHeaders.Add("X-Research-Key",key);
    client.DefaultRequestHeaders.Add("X-Collection-Worker","1");
    const string url="https://ozonresearch.space.fast/api/research/worker";
    Console.WriteLine("COLLECTION_WORKER_STARTED mode=sequential completion-delay=1s paused-poll=5s publish-recovery=bounded");
    int publishErrors=0;
    while(!ct.IsCancellationRequested)
    {
        long wait=1000;
        try
        {
            using var body=new StringContent("{}",Encoding.UTF8,"application/json");
            using var r=await client.PostAsync(url,body,ct);
            if(!r.IsSuccessStatusCode)
            {
                wait=900000;
                var retry=r.Headers.RetryAfter;
                if(retry?.Delta!=null)wait=Math.Max(wait,(long)retry.Delta.Value.TotalMilliseconds);
                else if(retry?.Date!=null)wait=Math.Max(wait,(long)(retry.Date.Value-DateTimeOffset.UtcNow).TotalMilliseconds);
                Console.WriteLine("COLLECTION_WORKER_HTTP "+(int)r.StatusCode);
            }
            else
            {
                var result=JObject.Parse(await r.Content.ReadAsStringAsync(ct));
                if(result["error"]==null)publishErrors=0;
                if(result.Value<bool?>("creditsExhausted")==true)wait=300000;
                else if(result.Value<bool?>("paused")==true||result.Value<bool?>("done")==true)wait=5000;
                else if(result.Value<bool?>("waiting")==true)
                    wait=Math.Max(1000,(result.Value<long?>("next")??0)-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                else if(result.Value<bool?>("busy")==true)wait=2000;
                else if(result["error"]!=null)
                {
                    var error=result.Value<string>("error")??"";
                    var retryMs=result.Value<long?>("retryMs");
                    // A stopped empty-list scan is not a transport/rate-limit failure.
                    // Poll the server for an explicit restart; it enforces the persisted cooldown.
                    wait=retryMs.GetValueOrDefault()<=0 && error.StartsWith("Arama sonuçları yok; sayfa ",StringComparison.Ordinal)
                        ?5000:Math.Max(60000,retryMs??900000);
                    // A live deployment switch may invalidate an in-flight database operation.
                    // Retry only the normal live entrypoint, with its persisted cursor and lock.
                    if(error.Equals("SpacefastDbError: A preview version reaches only its own D1 databases.",StringComparison.Ordinal) && retryMs.GetValueOrDefault()<=0 && ++publishErrors<=3)wait=10000;
                    Console.WriteLine("COLLECTION_WORKER_ERROR "+error+" retryMs="+wait);
                }
                else if(result.Value<int?>("http")==200)
                    Console.WriteLine("COLLECTION_WORKER_RESULT brand="+result.Value<string>("brand")+" page="+result.Value<int?>("page")+" added="+result.Value<int?>("added")+" credits="+result.Value<string>("remainingCredits"));
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
        catch(Exception ex){wait=900000;Console.WriteLine("COLLECTION_WORKER_ERROR "+ex.GetType().Name);}
        // Begin the next request only after this request has fully completed.
        try{await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(wait,1000,86400000)),ct);}catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
    }
}

static async Task RunResearchWorker(CancellationToken ct)
{
    var key=Environment.GetEnvironmentVariable("AKAKCE_SERVICE_KEY");
    if(string.IsNullOrWhiteSpace(key)||Environment.GetEnvironmentVariable("RESEARCH_WORKER_ENABLED")=="0"){Console.WriteLine("RESEARCH_WORKER_WAITING_FOR_CREDENTIAL");return;}
    const string bridgeUrl="https://ozonresearch.space.fast/api/research/worker";
    var localUrl="http://127.0.0.1:"+(Environment.GetEnvironmentVariable("PORT")??"8080");
    using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){Timeout=TimeSpan.FromSeconds(40)};
    client.DefaultRequestHeaders.Add("X-Research-Key",key);
    static long Now()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static long Backoff(Exception ex)
    {
        if(ex.Data["retryMs"] is long retry)return Math.Clamp(retry,10000,86400000);
        return 900000;
    }
    async Task<JObject> Read(HttpResponseMessage response,string stage)
    {
        var raw=await response.Content.ReadAsStringAsync(ct);
        JObject? data=null;
        try{data=JObject.Parse(raw);}catch(Newtonsoft.Json.JsonException){}
        if(!response.IsSuccessStatusCode||data==null||data["error"]!=null)
        {
            var status=(int)response.StatusCode;
            var msg=data?.Value<string>("error")??"HTTP "+status;
            if(msg.Length>200)msg=msg[..200];
            var ex=new HttpRequestException(stage+": "+msg,null,response.StatusCode);
            long delay=900000;
            var after=response.Headers.RetryAfter;
            if(after?.Delta!=null)delay=(long)Math.Ceiling(after.Delta.Value.TotalMilliseconds);
            else if(after?.Date!=null)delay=(long)Math.Ceiling((after.Date.Value-DateTimeOffset.UtcNow).TotalMilliseconds);
            else if(data?["retryMs"]?.Type==JTokenType.Integer)delay=data.Value<long>("retryMs");
            ex.Data["retryMs"]=Math.Clamp(delay,10000,86400000);
            throw ex;
        }
        return data;
    }
    async Task<JObject> Bridge(string op,string? lease=null,JObject? product=null,JObject? result=null,long cooldownMs=0,bool blocked=false)
    {
        var payload=new JObject{{"op",op}};
        if(lease!=null)payload["lease"]=lease;
        if(product!=null)payload["product"]=product;
        if(result!=null)payload["result"]=result;
        if(cooldownMs>0)payload["cooldownMs"]=cooldownMs;
        if(blocked)payload["blocked"]=true;
        using var body=new StringContent(payload.ToString(Newtonsoft.Json.Formatting.None),Encoding.UTF8,"application/json");
        using var request=new HttpRequestMessage(HttpMethod.Post,bridgeUrl){Content=body};
        using var response=await client.SendAsync(request,ct);
        return await Read(response,"Spacefast/"+op);
    }
    static void Clear(JObject p,params string[] names){foreach(var name in names)p.Remove(name);}
    static string? SafeHttps(JToken? value,bool product=false)
    {
        if(!Uri.TryCreate(value?.ToString(),UriKind.Absolute,out var uri)||uri.Scheme!="https")return null;
        if(product&&uri.Host!="akakce.com"&&uri.Host!="www.akakce.com")return null;
        if(product&&!System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath,@",\d+\.html$",System.Text.RegularExpressions.RegexOptions.IgnoreCase))return null;
        return uri.AbsoluteUri;
    }
    int consecutiveMissingLists=0;
    string? lastMissingListSku=null;
    ResearchRules.SelfTest();
    Console.WriteLine("RESEARCH_WORKER_STARTED "+ResearchRules.Engine);
    while(!ct.IsCancellationRequested)
    {
        string? lease=null;
        JObject? p=null;
        long wait=10000;
        try
        {
            var claim=await Bridge("claim");
            if(claim.Value<bool?>("paused")==true||claim.Value<bool?>("idle")==true){wait=30000;}
            else if(claim.Value<bool?>("waiting")==true){wait=Math.Clamp((claim.Value<long?>("next")??Now()+10000)-Now(),10000,30000);}
            else if(claim.Value<bool?>("busy")==true){wait=10000;}
            else
            {
                lease=claim.Value<string>("lease")??throw new InvalidOperationException("Lease missing");
                p=claim["product"] as JObject??throw new InvalidOperationException("Product missing");
                var sku=p["Sku"]?.ToString()??"";
                var prepared=p["PreparedQueries"] as JArray;
                string[] queries;
                if(p.Value<string>("ResearchEngine")!=ResearchRules.Engine||prepared==null||prepared.Count==0)
                {
                    var translated=await Bridge("translate",lease);
                    queries=(translated["queries"] as JArray??new JArray()).Values<string>().Where(x=>!string.IsNullOrWhiteSpace(x)&&x.Length<=200&&!System.Text.RegularExpressions.Regex.IsMatch(x,@"[\u0400-\u052f]")).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
                    if(queries.Length==0)throw new InvalidOperationException("Ürün arama sorgusu oluşturulamadı");
                }
                else queries=prepared.Values<string>().ToArray()!;
                if(p.Value<string>("ResearchEngine")!=ResearchRules.Engine||prepared==null||!prepared.Values<string>().SequenceEqual(queries))
                {
                    p["QueryIndex"]=0;
                    Clear(p,"ResearchCandidates","ResearchBest","ResearchTrace","ResearchUncertainQueries");
                }
                p["ResearchEngine"]=ResearchRules.Engine;
                p["PreparedQueries"]=new JArray(queries);
                p["AkakceStatus"]="Pending";
                Clear(p,"AkakceError","ResearchRetryAt");
                int index=Math.Clamp(p.Value<int?>("QueryIndex")??0,0,queries.Length-1);
                var q=queries[index];
                long searchCooldown=45000;
                using(var response=await client.GetAsync(localUrl+"/akakce/search?q="+Uri.EscapeDataString(q),ct))
                {
                    var a=await Read(response,"Akakce");
                    consecutiveMissingLists=0;lastMissingListSku=null;
                    if(a["candidates"] is not JArray source)throw new InvalidOperationException("Akakce candidates missing");
                    searchCooldown=(long)Math.Ceiling(Math.Clamp(a.Value<double?>("minIntervalSeconds")??60,45,86400)*1000);
                    var ai=source.Count>0?await Bridge("match",lease,result:new JObject{{"candidates",new JArray(source.OfType<JObject>().Take(20).Select(x=>new JObject{{"code",x["code"]?.DeepClone()},{"name",x["name"]?.DeepClone()},{"brand",x["brand"]?.DeepClone()},{"url",x["url"]?.DeepClone()},{"price",x["price"]?.DeepClone()}}))}}):new JObject{{"matches",new JArray()}};
                    if(ai["matches"] is not JArray aiMatches)throw new InvalidOperationException("Groq matches missing");
                    JObject? best=null;
                    var trace=p["ResearchTrace"]?["matches"] as JArray??new JArray();
                    trace=(JArray)trace.DeepClone();
                    var current=new List<JObject>();
                    foreach(var x in source.OfType<JObject>().Take(20))
                    {
                        if(string.IsNullOrWhiteSpace(x.Value<string>("name"))||x.Value<decimal?>("price") is not >0||string.IsNullOrWhiteSpace(x["code"]?.ToString()))continue;
                        var candidate=new JObject{{"code",x["code"]?.DeepClone()},{"name",x.Value<string>("name")},{"brand",x.Value<string>("brand")},{"price",x.Value<decimal>("price")},{"url",SafeHttps(x["url"],true)},{"imageUrl",SafeHttps(x["imageUrl"])}};
                        var result=ResearchRules.Match(p,candidate);
                        var verdict=aiMatches.OfType<JObject>().FirstOrDefault(v=>v["code"]?.ToString()==candidate["code"]?.ToString());
                        var aiScore=verdict?.Value<double?>("score")??0;
                        bool accepted=verdict?.Value<bool?>("matched")==true&&aiScore>=95&&aiScore<=100&&result.Score>=95&&candidate.Value<string>("url")!=null;
                        current.Add(new JObject{{"code",candidate["code"]?.DeepClone()},{"name",candidate.Value<string>("name")},{"url",candidate.Value<string>("url")},{"price",candidate["price"]?.DeepClone()},{"score",aiScore},{"rulesScore",result.Score},{"matched",accepted},{"reason",verdict?.Value<string>("reason")},{"rulesReason",result.Reason},{"queryIndex",index}});
                        if(accepted&&(best==null||candidate.Value<decimal>("price")<best.Value<decimal>("price")))
                        {
                            best=candidate;best["score"]=aiScore;best["reason"]=verdict?.Value<string>("reason");best["query"]=q;
                        }
                    }
                    foreach(var item in current.OrderByDescending(x=>x.Value<int>("score")).Take(8))trace.Add(item);
                    p["ResearchTrace"]=new JObject{{"query",q},{"candidates",source.Count},{"matches",trace}};
                    p["QueryIndex"]=index+1;
                    Clear(p,"ResearchCandidates","ResearchBest");
                    if(best!=null)p["ResearchBest"]=best;
                    else if(index+1<queries.Length)
                    {
                        // Persist progress and release the lease before the next permitted request.
                        p["IsMatched"]=false;p["IsAkakceChecked"]=false;
                        await Bridge("finish",lease,p,new JObject{{"step","alternative"},{"engine",ResearchRules.Engine},{"status","Pending"},{"queries",index+1}},cooldownMs:searchCooldown);
                        lease=null;
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(searchCooldown,900000)),ct);
                        continue;
                    }
                }
                // Existing partially processed rows have already tested their first query.
                // Preserve a valid match found before this migration, without issuing further searches.
                var hit=p["ResearchBest"] as JObject;
                var hitScore=hit?.Value<double?>("score")??0;
                var hitUrl=SafeHttps(hit?["url"],true);
                bool matched=hit!=null&&hitScore>=95&&hitScore<=100&&hit.Value<decimal?>("price") is >0&&hitUrl!=null&&Uri.TryCreate(hitUrl,UriKind.Absolute,out var hitUri)&&hitUri.AbsolutePath.EndsWith(","+hit["code"]?.ToString()+".html",StringComparison.OrdinalIgnoreCase);
                if(!matched && p["ResearchUncertainQueries"] is JArray unresolved && unresolved.Count>0)
                {
                    p["QueryIndex"]=unresolved.Values<int>().Min();
                    p.Remove("ResearchUncertainQueries");
                    throw new HttpRequestException("Akakce: unresolved earlier search",null,HttpStatusCode.BadGateway);
                }
                p.Remove("ResearchUncertainQueries");
                p["AkakceStatus"]=matched?"Matched":"NoMatch";
                p["IsMatched"]=matched;p["IsAkakceChecked"]=true;
                p["AkakceCheckedAt"]=DateTimeOffset.UtcNow.ToString("o");
                Clear(p,"AkakceProductCode","AkakceProductName","AkakcePrice","AkakceProductUrl","AkakceImageUrl","AkakceSearchUrl","MatchScore","MatchReason");
                if(matched)
                {
                    p["AkakceProductCode"]=hit!["code"]?.DeepClone();
                    p["AkakceProductName"]=hit.Value<string>("name");
                    p["AkakcePrice"]=hit.Value<decimal>("price");
                    p["AkakceProductUrl"]=SafeHttps(hit["url"],true);
                    p["AkakceImageUrl"]=SafeHttps(hit["imageUrl"]);
                    p["AkakceSearchUrl"]="https://www.akakce.com/arama/?q="+Uri.EscapeDataString(q);
                    p["MatchScore"]=hitScore;p["MatchReason"]=hit.Value<string>("reason");
                }
                Clear(p,"ResearchCandidates","ResearchBest","ResearchRetryAt","ResearchAttempts","AkakceError");
                await Bridge("finish",lease,p,new JObject{{"step","matched"},{"engine",ResearchRules.Engine},{"status",p.Value<string>("AkakceStatus")},{"price",p["AkakcePrice"]?.DeepClone()},{"queries",p.Value<int?>("QueryIndex")??1}},cooldownMs:searchCooldown);
                Console.WriteLine("RESEARCH_WORKER_RESULT "+sku+" "+p.Value<string>("AkakceStatus")+" score="+(p["MatchScore"]?.ToString()??"-"));
                lease=null;
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
        catch(Exception ex)
        {
            var delay=Backoff(ex);
            // A live publish can briefly invalidate the database route; retry the normal live endpoint only.
            if(p==null && ex is HttpRequestException && ex.Message=="Spacefast/claim: A preview version reaches only its own D1 databases.")delay=30000;
            bool missingList=p!=null&&ex is HttpRequestException&&ex.Message=="Akakce: PRODUCT_LIST_MISSING";
            if(missingList){var failedSku=p!["Sku"]?.ToString();if(lastMissingListSku!=failedSku)consecutiveMissingLists++;lastMissingListSku=failedSku;}else{consecutiveMissingLists=0;lastMissingListSku=null;}
            // A missing product list is not proof of zero results. Try another permitted query,
            // preserving the uncertain query for later retry if no verified match is found.
            if(missingList && p!=null && lease!=null && p["PreparedQueries"] is JArray alternatives)
            {
                int failedIndex=p.Value<int?>("QueryIndex")??0;
                if(failedIndex+1<alternatives.Count)
                {
                    var uncertain=p["ResearchUncertainQueries"] as JArray??new JArray();
                    if(!uncertain.Values<int>().Contains(failedIndex))uncertain.Add(failedIndex);
                    p["ResearchUncertainQueries"]=uncertain.DeepClone();
                    p["QueryIndex"]=failedIndex+1;
                    p["AkakceStatus"]="Pending";
                    try
                    {
                        await Bridge("finish",lease,p,new JObject{{"step","alternative_after_missing_list"},{"status","Pending"},{"engine",ResearchRules.Engine}},cooldownMs:60000);
                        lease=null;
                        await Task.Delay(TimeSpan.FromSeconds(60),ct);
                        continue;
                    }
                    catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
                    catch(Exception e){Console.WriteLine("RESEARCH_WORKER_SAVE_ERROR "+e.GetType().Name);}
                }
            }
            // An isolated parser failure is product-specific. Repeated failures keep the full backoff.
            bool unresolved=p!=null&&ex is HttpRequestException&&ex.Message=="Akakce: unresolved earlier search";
            bool invalidGroq=p!=null&&ex is HttpRequestException ge&&ge.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.UnavailableForLegalReasons)&&(ex.Message=="Spacefast/translate: Groq geçersiz JSON içeriği"||ex.Message=="Spacefast/match: Groq geçersiz JSON içeriği");
            if(invalidGroq)Console.WriteLine("RESEARCH_GROQ_PRODUCT_RETRY "+(int?)((HttpRequestException)ex).StatusCode);
            long globalDelay=(missingList&&consecutiveMissingLists<3||unresolved||invalidGroq)?Math.Min(delay,60000):delay;
            bool blocked=ex is HttpRequestException he&&he.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.UnavailableForLegalReasons;
            Console.WriteLine("RESEARCH_WORKER_ERROR "+ex.GetType().Name+" "+ex.Message[..Math.Min(ex.Message.Length,220)]);
            if(p!=null&&lease!=null)
            {
                try
                {
                    p["AkakceStatus"]="Error";
                    p["AkakceError"]=ex.Message[..Math.Min(ex.Message.Length,300)];
                    p["ResearchAttempts"]=(p.Value<int?>("ResearchAttempts")??0)+1;
                    p["ResearchRetryAt"]=Now()+delay;
                    await Bridge("finish",lease,p,new JObject{{"error",p["AkakceError"]?.DeepClone()},{"blocked",blocked},{"retryAt",p["ResearchRetryAt"]?.DeepClone()}},globalDelay,blocked);
                    lease=null;
                }
                catch(Exception e){Console.WriteLine("RESEARCH_WORKER_SAVE_ERROR "+e.GetType().Name);}
            }
            wait=Math.Min(globalDelay,900000);
        }
        finally
        {
            if(lease!=null&&!ct.IsCancellationRequested)
            {
                try{await Bridge("release",lease);}catch(Exception e){Console.WriteLine("RESEARCH_WORKER_RELEASE_ERROR "+e.GetType().Name);}
            }
        }
        try{await Task.Delay(TimeSpan.FromMilliseconds(wait),ct);}catch(OperationCanceledException){break;}
    }
}

static class ResearchRules
{
    const string Version="groq-rules-v8";
    static readonly (string Key,string Pattern,string Query)[] Series={
        ("pitt graphite matt",@"\bpitt\s+graphite\s+matt\b","Pitt Graphite Matt"),
        ("pitt graphite",@"\bpitt\s+graphite\b(?!\s+matt\b)","Pitt Graphite"),
        ("atopicare",@"\batopicare\b","Atopicare"),
        ("bioxcin forte",@"\bbioxcin\s+forte\b","Bioxcin Forte"),
        ("keratin argan",@"\bkeratin\s+(?:ve\s+|and\s+)?argan\b|\bargan\s+(?:ve\s+|and\s+)?keratin\b","Keratin Argan"),
        ("nourishing oils",@"\bnourishing\s+oils\b|\bbesleyici\s+yaglar\b","Nourishing Oils"),
        ("connector",@"\bconnector\b","Connector"),
        ("connector dino",@"\bdino(?:saur)?\b","Dino"),
        ("pitt pastel",@"\bpitt\s+pastel\b","Pitt Pastel"),
        ("pitt monochrome",@"\bpitt\s+monochrome\b","Pitt Monochrome"),
        ("castell 9000",@"\b(?:castell\s+)?9000\b","Castell 9000"),
        ("polychromos",@"\bpolychromos\b","Polychromos"),
        ("goldfaber aqua",@"\bgoldfaber\s+aqua\b","Goldfaber Aqua"),
        ("goldfaber",@"\bgoldfaber\b(?!\s+aqua\b)","Goldfaber"),
        ("albrecht durer",@"\balbrecht\s+durer\b","Albrecht Dürer"),
        ("art set",@"\bart\s+set\b","Art Set"),
        ("design set",@"\bdesign\s+set\b","Design Set"),
        ("black edition",@"\bblack\s+edition\b","Black Edition"),
        ("ecco pigment",@"\becco\s+pigment\b","Ecco Pigment"),
        ("hexo",@"\bhexo\b","Hexo"),
        ("castle",@"\bcastle\b|\bзамок\b|\bkale\b","Castle"),
        ("grip",@"\bgrip\b","Grip"),
        ("soft pastel",@"\bsoft\s+pastels?\b|\bsoft\s+mini\b|\btoz\s+pastel\b|сух(?:ая|ие|ой)\s+.*пастел|пастел\w*\s+сух","Soft pastel"),
        ("oil pastel",@"\boil\s+pastels?\b|\byagli\s+pastel\b|маслян\w*|масля\w*","yağlı pastel"),
        ("creative studio",@"\bcreative\s+studio\b","Creative Studio")
    };
    static readonly (string Key,string Pattern,string Query)[] Types={
        ("oil pastel",@"\boil\s+pastels?\b|\byagli\s+pastel\b|масля\w*","yağlı pastel"),
        ("soft pastel",@"\bsoft\s+pastels?\b|\bsoft\s+mini\b|\btoz\s+pastel\b|сух\w*\s+.*пастел|пастел\w*\s+сух","toz pastel"),
        ("watercolor pencil",@"акварельн\w*|sulu\s+boya\s+kalem|suluboya\s+kalem|goldfaber\s+aqua|albrecht\s+durer","suluboya kalemi"),
        ("colored pencil",@"цветн\w*\s+.*карандаш|карандаш\w*\s+цветн|polychromos|kuru\s+boya|renkli\s+kalem|colored\s+pencil","kuru boya"),
        ("graphite pencil",@"чернографит|графит\w*|graphite|kursun\s+kalem|castell\s+9000|\b9000\b","kurşun kalem"),
        ("art set",@"набор\s+.*графическ|художественн\w*\s+набор|pitt\s+monochrome|cizim\s+seti|cizim\s+takimi","çizim seti"),
        ("fountain pen",@"перьев\w*\s+ручк|dolma\s+kalem|fountain\s+pen","dolma kalem"),
        ("ballpoint",@"шариков\w*\s+ручк|tukenmez\s+kalem|ballpoint","tükenmez kalem"),
        ("mechanical pencil",@"механическ\w*\s+карандаш|versatil|mekanik\s+kalem|mechanical\s+pencil","versatil kalem"),
        ("nozzle",@"форсунк|распылитель|nozul|puskurtme|nozzle","püskürtme nozulu"),
        ("pliers",@"плоскогубц|пассатиж|клещи|pense|kargaburun|pliers","pense"),
        ("pan",@"сковород|tava|frying\s+pan","tava"),
        ("pot",@"кастрюл|tencere|saucepan","tencere"),
        ("scissors",@"ножниц|makas|scissors","makas"),
        ("screwdriver",@"отвертк|отвёртк|tornavida|screwdriver","tornavida"),
        ("socket",@"торцев\w*\s+головк|lokma\s+takimi|socket\s+set","lokma takımı"),
        ("pastel pencil",@"\bpitt\s+pastel\b|пастельн\w*\s+карандаш","pastel boya kalemi"),
        ("felt pen",@"фломастер|kece[l]?i\s+kalem|felt\s+tip","keçeli kalem"),
        ("skin cream",@"крем\b|\bkrem\b|skin\s+cream|moisturizing\s+cream","krem"),
        ("shower gel",@"гель\s+для\s+душа|dus\s+jeli|shower\s+gel","duş jeli"),
        ("wet wipes",@"влажн\w*\s+салфет|islak\s+mendil|temizlik\s+mendili|wet\s+wipes","ıslak mendil"),
        ("soap",@"\bмыло\b|\bsabun\b|\bsoap\b","sabun"),
        ("shampoo",@"шампун|sampuan|shampoo","şampuan"),
        ("toothbrush",@"зубн\w*\s+щетк|dis\s+fircasi|toothbrush","diş fırçası"),
        ("bottle",@"бутылочк|biberon|baby\s+bottle","biberon"),
        ("puzzle",@"пазл|puzzle","puzzle"),
        ("notebook",@"блокнот|тетрад|defter|notebook","defter")
    };
    static readonly (string Key,string Pattern,string Query)[] Variants={
        ("wood",@"деревянн\w*|ahsap\s+(?:kutu\w*|kasa\w*)|wooden\s+(?:box|case)","ahşap kutu"),
        ("metal box",@"металлическ\w*\s+(?:кейс|коробк|пенал|футляр)|metal\s+(?:kutu\w*|case|box|kalemlik)|teneke\s+kutu","metal kutu"),
        ("cardboard",@"картонн\w*|karton\s+kutu|cardboard","karton kutu"),
        ("conditioner",@"кондиционер|sac\s+kremi|hair\s+conditioner","saç kremi"),
        ("anti dandruff",@"перхот|kepek|anti\s+dandruff","kepeğe karşı"),
        ("hair loss",@"выпадени\w*(?:\s+\p{L}+){0,5}\s+волос|sac\s+dokulme|hair\s+loss","saç dökülmesine karşı"),
        ("repair",@"восстанавливающ\w*|onarici|repairing","onarıcı"),
        ("volume care",@"дополнительн\w*\s+об[ъь]ем|об[ъь]ем\s+и\s+сил|hacim|volumizing","hacim"),
        ("mini",@"\bmini\b|мини","mini"),
        ("metallic",@"металлик|металлизир|metalik|metallic","metalik"),
        ("black",@"черн(?:ый|ая|ое|ые|ого)\b|\bsiyah\b|\bblack\b(?!\s+edition)","siyah"),
        ("red",@"красн(?:ый|ая|ое|ые|ого)\b|\bkirmizi\b|\bred\b","kırmızı"),
        ("blue",@"син(?:ий|яя|ее|ие|его)\b|\bmavi\b|\bblue\b","mavi"),
        ("green",@"зелен(?:ый|ая|ое|ые|ого)\b|\byesil\b|\bgreen\b","yeşil"),
        ("white",@"бел(?:ый|ая|ое|ые|ого)\b|\bbeyaz\b|\bwhite\b","beyaz")
    };
    static readonly HashSet<string> Generic=new(StringComparer.Ordinal){"set","kit","professional","pro","classic","original","new","art","design","pencil","pencils","color","colors","colour","colours","pack","piece","pieces","pcs","creative","studio","soft","mini","oil","pastel","pastels","metal","box","wooden","case","black","white","red","green","blue","fountain","ballpoint","mechanical","watercolor","watercolour","turkey","made","in","and","with","for","the","x","mm","cm","ml","gr","kg","l","g","b","h","hb","f"};
    static string Norm(string? s)
    {
        var b=new StringBuilder();
        foreach(char c in (s??"").ToLowerInvariant().Replace('ı','i').Replace('ё','е'))
        {
            if(c>='\u0400'&&c<='\u052f'){b.Append(c);continue;}
            foreach(char d in c.ToString().Normalize(NormalizationForm.FormD))
                if(System.Globalization.CharUnicodeInfo.GetUnicodeCategory(d)!=System.Globalization.UnicodeCategory.NonSpacingMark)b.Append(d);
        }
        var v=b.ToString().Normalize(NormalizationForm.FormC).Replace('’','\'').Replace('×','x');
        v=Regex.Replace(v,@"(?<=\d),(?=\d)",".");
        return Regex.Replace(v,@"[\u2010-\u2015\u2212]", "-").Trim();
    }
    static string Words(string? s)=>Regex.Replace(Norm(s),@"[^\p{L}\p{N}]+"," ").Trim();
    static string Compact(string? s)=>Regex.Replace(Words(s),@"\s+","");
    static bool Has(string s,string pattern)=>Regex.IsMatch(s,pattern,RegexOptions.CultureInvariant);
    static bool ContainsPhrase(string text,string phrase)=>(" "+Words(text)+" ").Contains(" "+Words(phrase)+" ",StringComparison.Ordinal);
    static HashSet<string> Tags(string text,(string Key,string Pattern,string Query)[] table)=>table.Where(x=>Has(Words(text),x.Pattern)).Select(x=>x.Key).ToHashSet(StringComparer.Ordinal);
    static string? Type(string text)=>Types.FirstOrDefault(x=>Has(Words(text),x.Pattern)).Key;
    static HashSet<string> Qty(string text)
    {
        var a=new HashSet<string>(StringComparer.Ordinal);
        foreach(Match m in Regex.Matches(Norm(text),@"(?<![\p{L}\p{N}])(\d+)\s*(?:[' ]?(?:li|lu|lik|luk)\b|adet\b|parca\b|renk(?:li)?\b|kalem(?:ler)?\b|цвет(?:ов|а)?\b|карандаш(?:ей|а)?\b|предмет(?:ов|а)?\b|шт\b|штук(?:и|а)?\b|pcs\b|pieces?\b|colou?rs?\b)"))
            a.Add(m.Groups[1].Value);
        return a;
    }
    static HashSet<string> Measurements(string text)
    {
        var a=new HashSet<string>(StringComparer.Ordinal);
        foreach(Match m in Regex.Matches(Norm(text),@"(?<![\p{L}\p{N}])(\d+(?:\.\d+)?)\s*(мм|см|мл|кг|mm|cm|ml|kg|gr|г|g|л|l)(?![\p{L}])")){
            if(!decimal.TryParse(m.Groups[1].Value,System.Globalization.NumberStyles.Number,System.Globalization.CultureInfo.InvariantCulture,out var n))continue;
            var u=m.Groups[2].Value;
            var (unit,factor)=u switch{"см" or "cm"=>("mm",10m),"мм" or "mm"=>("mm",1m),"мл" or "ml"=>("ml",1m),"л" or "l"=>("ml",1000m),"кг" or "kg"=>("g",1000m),_=>("g",1m)};
            a.Add(unit+":"+(n*factor).ToString("G29",System.Globalization.CultureInfo.InvariantCulture));
        }
        return a;
    }
    static HashSet<string> Grades(string text)=>Regex.Matches(Norm(text),@"(?<![a-z0-9])(?:[2-9][bh]|hb)(?![a-z0-9])").Select(m=>m.Value).ToHashSet(StringComparer.Ordinal);
    static string[] Codes(string text)
    {
        var s=Norm(text);
        var a=Regex.Matches(s,@"(?<![a-z0-9])(?:\d{6,14}|[a-z]{1,6}[- ]?\d{3,}[a-z0-9-]*|\d{2}\s+\d{2}\s+\d{3})(?![a-z0-9])").Select(m=>Compact(m.Value)).Distinct().ToArray();
        return a;
    }
    static string[] ModelWords(string text,string brand)
    {
        string s=Words(text),b=Words(brand);
        if(b.Length>0)s=s.Replace(b," ");
        var known=Series.SelectMany(x=>Words(x.Query).Split(' ')).ToHashSet(StringComparer.Ordinal);
        return Regex.Matches(s,@"\b[a-z][a-z0-9]{2,}\b").Select(m=>m.Value).Where(x=>!Generic.Contains(x)&&!known.Contains(x)&&!(x=="dinosaur"&&Has(s,@"\bconnector\b"))&&!Words(brand).Split(' ').Contains(x)).Distinct().ToArray();
    }
    // Known names aid discovery, never restrict collection. Unknown names may be confirmed
    // from a structured candidate brand if that brand appears verbatim in both titles.
    static string BrandFor(JObject p)
    {
        var stored=p.Value<string>("Brand")?.Trim();
        if(!string.IsNullOrWhiteSpace(stored))return stored;
        var title=p.Value<string>("Name")??"";
        var names=new[]{"Faber-Castell","Bioxcin","Dalan","Palmolive","Nishman","ExtraHair","Softto Plus","Sleepy","Predox","Bella Veza","MiSQWO","Bosch","Tefal","Korkmaz","Karaca","Paşabahçe","Arko","Eyüp Sabri Tuncer","Farmasi","Otacı","Hobby","Duru","Bingo","Peros","ABC","Uni Baby","Mustela","Sebamed","Nivea","L'Oréal","Garnier","Bioderma","Knipex","Makita","Pilot","Pentel","LEGO"};
        return names.OrderByDescending(n=>n.Length).FirstOrDefault(n=>ContainsPhrase(title,n))??"";
    }
    static string SearchBrand(JObject p)
    {
        var brand=BrandFor(p);if(brand.Length>0)return brand;
        var title=p.Value<string>("Name")??"";
        var names=new[]{"Brother","Canon","Epson","HP","InkTec","Panasonic","Casio","Sharpie","Hoco"};
        return names.FirstOrDefault(n=>ContainsPhrase(title,n))??"";
    }
    // Search codes may be shorter than strict identity codes. Use these only for discovery.
    static string[] DiscoveryCodes(string raw)
    {
        var matches=Regex.Matches(Norm(raw),@"(?<![\p{L}\p{N}])(?:[a-z]{1,6}[- ]?\d{2,}[a-z0-9-]*|\d[a-z][a-z0-9]{4,})(?![\p{L}\p{N}])");
        return matches.Select(m=>m.Value).Where(x=>!Has(x,@"^x\s*\d+$")).Distinct().Take(4).ToArray();
    }
    static string? FocusedQuery(JObject p)
    {
        var raw=p.Value<string>("Name")??"";var brand=SearchBrand(p);var norm=Norm(raw);
        if(brand=="Palmolive"&&Has(norm,@"гель\s+для\s+душа"))
        {
            // Mixed fragrance bundles must not be confused with one fragrance.
            var variants=new List<string>();
            if(Has(norm,@"спорт|\bsport\b"))variants.Add("Sport");
            if(Has(norm,@"цитрусов"))variants.Add("narenciye");
            if(Has(norm,@"арктическ"))variants.Add("Arctic");
            if(variants.Count==1&&!raw.Contains("+"))return string.Join(" ",new[]{"Palmolive Men",variants[0],"duş jeli"}.Concat(Regex.Matches(norm,@"\d+\s*мл").Select(m=>m.Value.Replace("мл"," ml")).Distinct()).Concat(Qty(raw).Select(n=>n+" adet")));
        }
        if(new[]{"Brother","Canon","Epson","HP","Panasonic","Casio"}.Contains(brand,StringComparer.OrdinalIgnoreCase))
        {
            var codes=DiscoveryCodes(raw);if(codes.Length>0)return brand+" "+codes[0];
        }
        return null;
    }
    public static string[] Queries(JObject p)
    {
        var raw=p.Value<string>("Name")??"";var brand=BrandFor(p);
        var q=new List<string>();
        void Add(string? v){v=v?.Trim();if(!string.IsNullOrWhiteSpace(v)&&v.Length<=200&&!v.Any(char.IsControl)&&!q.Any(x=>Words(x)==Words(v)))q.Add(v);}
        Add(p.Value<string>("ResearchReviewQuery"));
        Add(FocusedQuery(p));
        Add(Query(p));
        var codes=Codes(raw);
        var catalog=p["ResearchCatalogHint"]?.Value<string>("code");
        if(!string.IsNullOrWhiteSpace(brand)&&!string.IsNullOrWhiteSpace(catalog)&&Has(catalog,@"^[a-zA-Z0-9-]{5,25}$"))Add(brand+" "+catalog);
        if(codes.Length>0)Add(string.Join(" ",new[]{brand}.Concat(codes)));
        var text=Words(raw);
        var series=Series.Where(x=>x.Key!="creative studio"&&Has(text,x.Pattern)).Select(x=>x.Query);
        var shortParts=new[]{brand}.Concat(series).Concat(ModelWords(raw,brand).Take(4)).Concat(Qty(raw)).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase);
        var compact=string.Join(" ",shortParts);
        if(brand.Length>1&&Words(compact)!=Words(brand))Add(compact);
        return q.Take(3).ToArray();
    }
    public static string Query(JObject p)
    {
        var raw=p.Value<string>("Name")??"";var brand=BrandFor(p);
        var text=Words(raw);var pieces=new List<string>();
        void Add(string? s){if(!string.IsNullOrWhiteSpace(s)&&!pieces.Any(x=>Words(x)==Words(s)))pieces.Add(s);}
        Add(brand);
        foreach(var x in Series)if(x.Key!="creative studio"&&Has(text,x.Pattern))Add(x.Query);
        foreach(var code in Codes(raw))Add(code);
        foreach(var w in ModelWords(raw,brand).Take(6))Add(w);
        var type=Types.FirstOrDefault(x=>Has(text,x.Pattern));Add(type.Query);
        foreach(var q in Qty(raw))Add(q+" adet");
        foreach(Match m in Regex.Matches(Norm(raw),@"(?<![\p{L}\p{N}])\d+(?:\.\d+)?\s*(мм|см|мл|кг|mm|cm|ml|kg|gr|г|g|л|l)(?![\p{L}])"))Add(m.Value.Replace("мм"," mm").Replace("см"," cm").Replace("мл"," ml").Replace("кг"," kg").Replace("г"," g").Replace("л"," l"));
        foreach(var x in Variants)if(Has(text,x.Pattern))Add(x.Query);
        foreach(var x in Grades(raw))Add(x);
        if(pieces.Count<=1)Add(string.Join(" ",Regex.Matches(raw,@"[A-Za-z0-9][A-Za-z0-9\-]*").Select(m=>m.Value).Take(8)));
        var qstr=string.Join(" ",pieces);return qstr.Length<=200?qstr:qstr[..200].Trim();
    }
    // Reviewed evidence may fill missing attributes, never override a contradictory title.
    static JObject? ReviewedDetails(JObject p,JObject x)
    {
        if(p["ResearchReviewedDetails"] is not JArray items)return null;
        foreach(var e in items.OfType<JObject>())
        {
            if(e.Value<string>("sourceName")!=p.Value<string>("Name")||
               e.Value<string>("brand")!=p.Value<string>("Brand")||
               e["candidateCode"]?.ToString()!=x["code"]?.ToString()||
               Words(e.Value<string>("candidateTitle"))!=Words(x.Value<string>("name")))continue;
            if(!Uri.TryCreate(e.Value<string>("productUrl"),UriKind.Absolute,out var a)||
               !Uri.TryCreate(x.Value<string>("url"),UriKind.Absolute,out var b)||
               !Uri.TryCreate(e.Value<string>("catalogUrl"),UriKind.Absolute,out var catalog)||
               a.Scheme!="https"||b.Scheme!="https"||catalog.Scheme!="https"||
               (a.Host!="www.akakce.com"&&a.Host!="akakce.com")||
               (b.Host!="www.akakce.com"&&b.Host!="akakce.com")||
               Uri.UnescapeDataString(a.AbsolutePath)!=Uri.UnescapeDataString(b.AbsolutePath)||
               !Regex.IsMatch(e.Value<string>("manufacturerCode")??"",@"^[a-zA-Z0-9-]{5,25}$"))continue;
            return e;
        }
        return null;
    }

    public static (int Score,string Reason) Match(JObject p,JObject x)
    {
        var raw=p.Value<string>("Name")??"";var target=x.Value<string>("name")??"";var brand=BrandFor(p);
        var link=x.Value<string>("url")??"";var code=x["code"]?.ToString()??"";
        if(!Uri.TryCreate(link,UriKind.Absolute,out var u)||u.Scheme!="https"||(u.Host!="akakce.com"&&u.Host!="www.akakce.com")||string.IsNullOrEmpty(code)||!u.AbsolutePath.EndsWith(","+code+".html",StringComparison.OrdinalIgnoreCase))return (0,"Doğrudan ürün URL / kod eksik");
        var explicitBrand=x.Value<string>("brand")?.Trim();
        if(brand.Length<2&&!string.IsNullOrWhiteSpace(explicitBrand)&&ContainsPhrase(raw,explicitBrand))brand=explicitBrand;
        if(brand.Length<2||!ContainsPhrase(target,brand))return (0,"Marka doğrulanamadı");
        if(!string.IsNullOrWhiteSpace(explicitBrand)&&Compact(explicitBrand)!=Compact(brand))return (0,"Marka farklı");
        var s=Words(raw);var t=Words(target);
        var a=Tags(raw,Series);var b=Tags(target,Series);
        a.Remove("creative studio");b.Remove("creative studio");
        if(!a.SetEquals(b))return (20,"Seri veya model varyantı farklı/eksik");
        var sc=Codes(raw);var tc=Compact(target);
        if(sc.Any(c=>!tc.Contains(c,StringComparison.Ordinal)))return (20,"Üretici kodu farklı/eksik");
        var mw=ModelWords(raw,brand);
        if(mw.Any(w=>!ContainsPhrase(target,w)))return (20,"Latin model/seri adı eksik");
        var st=Type(raw);var tt=Type(target);
        if(st!=null&&st!=tt)return (55,"Ürün türü farklı/belirsiz");
        if(st==null&&sc.Length==0)return (55,"Ürün türü ve kesin üretici kodu yok");
        var sq=Qty(raw);var tq=Qty(target);
        if(!sq.SetEquals(tq))return (70,"Adet/renk sayısı farklı veya eksik");
        var sm=Measurements(raw);var tm=Measurements(target);
        if(!sm.SetEquals(tm))return (70,"Ölçü veya hacim farklı/belirsiz");
        var sv=Tags(raw,Variants);var tv=Tags(target,Variants);
        var urlTags=Tags(Uri.UnescapeDataString(u.AbsolutePath).Replace('-',' '),Variants);
        foreach(var key in new[]{"wood","metal box","cardboard"})if(urlTags.Contains(key))tv.Add(key);
        var evidence=ReviewedDetails(p,x);
        var package=evidence?.Value<string>("packaging");
        var packages=new[]{"wood","metal box","cardboard"};
        if(package!=null&&packages.Contains(package)&&sv.Contains(package)&&!tv.Overlaps(packages))tv.Add(package);
        if(!sv.SetEquals(tv))return (90,"Renk, kutu veya varyant farklı/belirsiz");
        // A mixed gift set cannot match an individual product even if its volume agrees.
        bool bundle(string v)=>Has(Norm(v),@"\+|набор|комплект|(?:hediye|bakim)\s+seti|\bbundle\b|\b(?:kit|kiti|seti|set|serum)\b|\b\d+\s*[xх×]\s*\d+|\b\d+\s*al\s*\d+\s*ode|\b\d+\s*adet");
        if(bundle(raw)&&!bundle(target)&&!(a.Contains("art set")||a.Contains("design set"))&&sq.Count==0&&sc.Length==0)return (90,"Karma paket içeriği doğrulanamadı");
        if(!bundle(raw)&&bundle(target)&&sq.Count==0&&(st is "shampoo" or "skin cream" or "shower gel"))return (70,"Tekli ürün yerine set veya çoklu paket");
        var sg=Grades(raw);var tg=Grades(target);
        if(sg.Count==0&&evidence?.Value<string>("sourceGrades") is string grades&&grades.Length<=40)
        {
            var confirmed=Grades(grades);
            if(confirmed.Count>0&&confirmed.SetEquals(tg))sg=confirmed;
        }
        if(!sg.SetEquals(tg))return (90,"Kalem derecesi farklı/belirsiz");
        // A model code or recognized family + explicit count/measure is necessary.
        if(sc.Length==0&&(a.Count==0||sq.Count==0&&sm.Count==0))return (90,"Kesin model ve paket kanıtı yetersiz");
        // Multiple source series and sets are never inferred from only a partial family.
        if(Has(s,@"\bнабор\b|\bкомплект\b|\bset\b")&&sq.Count==0&&sc.Length==0)return (90,"Set içeriği belirsiz");
        return (100,evidence!=null?"Kurallar ve kaynaklı ürün özellikleri uyumlu":"Kurallar: marka, model, tür, miktar, varyant ve ürün URL kodu uyumlu");
    }
    public static void SelfTest()
    {
        var samples=new (string Brand,string Source,string Candidate,bool Expected)[]{
            ("Faber-Castell","Faber-Castell Polychromos 24 цвета","Faber-Castell Polychromos 24'lü Kuru Boya Seti",true),
            ("Faber-Castell","Faber-Castell Polychromos 24 цвета","Faber-Castell Polychromos 12'li Kuru Boya Seti",false),
            ("Faber-Castell","Faber-Castell Castell 9000 Art Set 12 карандашей","Faber Castell Uzay Macerası 2B Kurşun Kalem 12 Adet",false),
            ("Faber-Castell","Faber-Castell Castell 9000 Art Set 12 карандашей","Faber Castell 9000 Art Set 12'li Kurşun Kalem",true),
            ("Faber-Castell","Faber-Castell Castell 9000 Design Set 12 карандашей","Faber Castell 9000 Art Set 12'li Kurşun Kalem",false),
            ("Faber-Castell","Faber-Castell Pitt Graphite Matt и Castell 9000","Faber-Castell Pitt Graphite Matt 6'lı Set",false),
            ("Faber-Castell","Faber-Castell Pitt Graphite Matt","Faber-Castell Pitt Graphite Matt 6'lı Set",false),
            ("Faber-Castell","Faber-Castell Polychromos 120 цветов деревянный кейс","Faber-Castell Polychromos Ahşap Kutulu 120'li Kuru Boya Seti",true),
            ("Faber-Castell","Faber-Castell Polychromos 120 цветов металлический кейс","Faber-Castell Polychromos Ahşap Kutulu 120'li Kuru Boya Seti",false),
            ("Faber-Castell","Faber-Castell Polychromos 120 цветов металлический кейс","Faber-Castell Polychromos Metal Kutulu 120'li Kuru Boya Seti",true),
            ("Faber-Castell","Faber-Castell Polychromos 120 цветов металлический кейс","Faber-Castell Polychromos 120'li Kuru Boya Seti",false),
            ("Faber-Castell","Faber-Castell Soft pastels 48 цветов мини мелки","Faber-Castell Creative Studio Soft Mini 48'li Toz Pastel Boya",true),
            ("Bosch","Комплект распылительных форсунок Bosch, 12000903","Bosch 1600A02Z9F 1/2 Cırcırlı 25 Parça Lokma Takımı",false),
            ("Knipex","Knipex 87 01 250 клещи","Knipex 87 01 250 Pense",true),
            ("Tefal","Tefal сковорода 28 см","Tefal 28 cm Tava",false),
            ("","Крем для лица и тела Bioxcin Atopicare увлажняющий, для сухой и атопичной кожи, с церамидами, 500 мл","Bioxcin Atopicare Atopiye Eğilimli Ciltler için Besleyici Krem 500 ml",true),
            ("","Крем Bioxcin Atopicare 500 мл","Bioxcin Atopicare Krem 250 ml",false),
            ("","Шампунь для волос Bioxcin Forte против интенсивного выпадения и для укрепления волос, 300 мл","Bioxcin Forte 300 ml Saç Dökülmesine Karşı Şampuan",true),
            ("","Шампунь для волос Bioxcin Forte против интенсивного выпадения и для укрепления волос, 300 мл","Bioxcin Forte 300 ml 2 Adet Saç Dökülmesine Karşı Şampuan",false),
            ("","Шампунь для волос Bioxcin Forte против интенсивного выпадения и для укрепления волос, 300 мл","Bioxcin Forte Yoğun Bakım Kiti 300 ml Dökülme Karşıtı Bitkisel Şampuan ve Serum Seti",false),
            ("","Шампунь для волос Bioxcin Keratin & Argan восстанавливающий, с кератином и аргановым маслом, 300 мл","Bioxcin Keratin & Argan 300 ml Onarıcı Şampuan",true),
            ("","Шампунь для волос Bioxcin Keratin & Argan восстанавливающий, с кератином и аргановым маслом, 300 мл","Bioxcin Keratin & Argan 3x300 ml Onarıcı Şampuan",false),
            ("","Шампунь для волос Bioxcin Keratin & Argan восстанавливающий, с кератином и аргановым маслом, 300 мл","Bioxcin Forte 300 ml Saç Dökülmesine Karşı Şampuan",false),
            ("","Шампунь для волос Bioxcin Forte против интенсивного выпадения и для укрепления волос, 300 мл","Bioxcin Forte Tanışma Kiti Yoğun Saç Dökülmesine Karşı Bitkisel Şampuan ve Serum 300 ml Normal Saçlar",false),
            ("Faber-Castell","Faber-Castell Фломастеры для рисования набор 20 цветов Connector Dinosaur","Faber-Castell Dino Connector 20'li Keçeli Kalem Seti",true),
            ("Faber-Castell","Faber-Castell Фломастеры для рисования набор 20 цветов Connector Dinosaur","Faber-Castell Connector Unicorn 20'li Keçeli Kalem Seti",false),
            ("","Dalan Подарочный Набор Шампунь 450 мл + Кондиционер Уход и Восстановление 450 мл","Dalan Zeytinyağlı Şampuan 450 ml",false)
        };
        int passed=0;
        foreach(var test in samples){
            var p=new JObject{{"Name",test.Source},{"Brand",test.Brand}};
            var x=new JObject{{"name",test.Candidate},{"code",123},{"url","https://www.akakce.com/test/en-ucuz-test-fiyati,123.html"}};
            var result=Match(p,x);if((result.Score>=95)==test.Expected)passed++;
            else Console.WriteLine("RULE_SELF_TEST_FAILED "+test.Source+" => "+result.Reason);
        }
        var reviewedSource=new JObject{{"Brand","Faber-Castell"},{"Name","Faber-Castell Polychromos 12 цветов металлический кейс"}};
        var reviewedCandidate=new JObject{{"name","Faber-Castell Polychromos 12'li Kuru Boya Seti"},{"code",123},{"url","https://www.akakce.com/test/en-ucuz-test-fiyati,123.html"}};
        var baseline=Match(reviewedSource,reviewedCandidate).Score<95;
        reviewedSource["ResearchReviewedDetails"]=new JArray(new JObject{
            {"sourceName",reviewedSource.Value<string>("Name")},{"brand","Faber-Castell"},
            {"candidateCode",123},{"candidateTitle",reviewedCandidate.Value<string>("name")},
            {"productUrl",reviewedCandidate.Value<string>("url")},{"catalogUrl","https://example.com/catalog/test"},{"manufacturerCode","110012"},{"packaging","metal box"}});
        var accepted=Match(reviewedSource,reviewedCandidate).Score>=95;
        reviewedCandidate["name"]="Faber-Castell Polychromos Ahşap Kutulu 12'li Kuru Boya Seti";
        var rejected=Match(reviewedSource,reviewedCandidate).Score<95;
        reviewedCandidate["name"]="Faber-Castell Polychromos 12'li Kuru Boya Seti";
        reviewedCandidate["code"]=124;reviewedCandidate["url"]="https://www.akakce.com/test/en-ucuz-test-fiyati,124.html";
        var differentId=Match(reviewedSource,reviewedCandidate).Score<95;
        passed+=(baseline?1:0)+(accepted?1:0)+(rejected?1:0)+(differentId?1:0);
        var discoveryTests=new[]{
            (new JObject{{"Name","Brothers Картридж Brother LC472XLC Cyan оригинал 1 шт"}},"Brother lc472xlc"),
            (new JObject{{"Name","Canon Чернила Canon GI-41 G1420 G2420 4 цвета"}},"Canon gi-41"),
            (new JObject{{"Name","Научный калькулятор Casio FX-991CW Черный"}},"Casio fx-991cw"),
            (new JObject{{"Name","Парфюмированный гель для душа Palmolive Мужской Спорт 750 мл 2 шт"}},"Palmolive Men Sport"),
            (new JObject{{"Name","Парфюмированный гель для душа Palmolive Мужской Арктический Ветер 750 мл 2 шт"}},"Palmolive Men Arctic")
        };
        foreach(var (product,expected) in discoveryTests){if(Queries(product).FirstOrDefault()?.StartsWith(expected,StringComparison.OrdinalIgnoreCase)==true)passed++;else Console.WriteLine("RULE_SELF_TEST_FAILED discovery "+expected);}
        var total=samples.Length+4+discoveryTests.Length;
        Console.WriteLine("RULE_SELF_TEST "+passed+"/"+total);
        if(passed!=total)throw new InvalidOperationException("Product rule self-tests failed");
    }
    public static string Engine=>Version;
}


sealed class AkakceBatchQueue {
    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    const int MaxItemsPerBatch = 1000, MaxOutstanding = 10000, MaxFetchAttempts = 3, MaxDeliveryAttempts = 8;
    readonly object sync = new();
    readonly Dictionary<string, Batch> batches = new(StringComparer.Ordinal);
    readonly HttpClient reader = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(70), MaxResponseContentBufferSize = 64L * 1024 * 1024 };
    readonly HttpClient webhook = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    readonly string? root;
    Control control = new();
    volatile bool storageReady;
    DateTimeOffset nextCleanup = DateTimeOffset.MinValue;
    sealed class Control {
        public Control() {}
        public string? PauseReason {get;set;}
        public DateTimeOffset? ResumeAfter {get;set;}
        public DateTimeOffset NextFetchAt {get;set;}
    }
    sealed class BatchRequest {
        public BatchRequest() {}
        public string? BatchId {get;set;}
        public List<RequestItem>? Items {get;set;}
    }
    sealed class RequestItem {
        public RequestItem() {}
        public string? ProductId {get;set;}
        public string? Url {get;set;}
    }
    sealed class Batch {
        public Batch() {}
        public string BatchId {get;set;} = "";
        public DateTimeOffset CreatedAt {get;set;}
        public DateTimeOffset UpdatedAt {get;set;}
        public List<Item> Items {get;set;} = new();
    }
    sealed class Item {
        public Item() {}
        public int Index {get;set;}
        public string ProductId {get;set;} = "";
        public string Url {get;set;} = "";
        public string State {get;set;} = "queued";
        public int FetchAttempts {get;set;}
        public int DeliveryAttempts {get;set;}
        public int RateLimitCount {get;set;}
        public DateTimeOffset NextAt {get;set;}
        public DateTimeOffset? CheckedAt {get;set;}
        public int? StatusCode {get;set;}
        public string? Error {get;set;}
        public int? WebhookStatusCode {get;set;}
    }
    AkakceBatchQueue() {
        var mount = Environment.GetEnvironmentVariable("RAILWAY_VOLUME_MOUNT_PATH");
        if (string.IsNullOrEmpty(mount) || !Directory.Exists(mount)) {
            Console.WriteLine("AKAKCE_BATCH_VOLUME_NOT_MOUNTED"); return;
        }
        root = Path.Combine(mount, "akakce-batch-v1");
        try {
            Directory.CreateDirectory(root);
            if (File.Exists(ControlPath)) control = JsonSerializer.Deserialize<Control>(File.ReadAllBytes(ControlPath), JsonOptions) ?? throw new IOException("Invalid control");
            foreach (var file in Directory.EnumerateFiles(root, "batch-*.json")) {
                var batch = JsonSerializer.Deserialize<Batch>(File.ReadAllBytes(file), JsonOptions) ?? throw new IOException("Invalid batch manifest");
                if (!ValidId(batch.BatchId) || file != BatchPath(batch.BatchId) || batch.Items.Count > MaxItemsPerBatch) throw new IOException("Invalid batch manifest");
                batches.Add(batch.BatchId, batch);
                bool changed = false;
                foreach (var item in batch.Items) {
                    string payload = PayloadPath(batch,item);
                    if (Terminal(item.State)) { if (File.Exists(payload)) File.Delete(payload); continue; }
                    if (File.Exists(payload)) {
                        if (item.State != "deliveryPending" && item.State != "deliveryFailed") {
                            using var doc = JsonDocument.Parse(File.ReadAllBytes(payload));
                            item.StatusCode = doc.RootElement.GetProperty("statusCode").GetInt32();
                            item.CheckedAt = doc.RootElement.GetProperty("checkedAt").GetDateTimeOffset();
                            var error = doc.RootElement.GetProperty("error");
                            item.Error = error.ValueKind == JsonValueKind.String ? error.GetString() : null;
                            item.State = "deliveryPending"; item.NextAt = DateTimeOffset.UtcNow; changed = true;
                        }
                    } else if (item.State == "processing") {
                        item.State = "queued"; item.NextAt = DateTimeOffset.UtcNow.AddSeconds(10); changed = true;
                    } else if (item.State is "deliveryPending" or "deliveryFailed") {
                        throw new IOException("Missing persisted webhook payload");
                    }
                }
                if (changed) Save(batch);
            }
            storageReady = true;
            Console.WriteLine("AKAKCE_BATCH_STORE_READY " + batches.Count);
        } catch (Exception ex) {
            Console.WriteLine("AKAKCE_BATCH_STORE_ERROR " + ex.GetType().Name);
            storageReady = false;
        }
    }
    string ControlPath => Path.Combine(root!, "control.json");
    string BatchPath(string id) => Path.Combine(root!, "batch-" + id + ".json");
    string PayloadPath(Batch b, Item i) => Path.Combine(root!, "event-" + b.BatchId + "-" + i.Index.ToString("D4") + ".json");
    static bool Terminal(string state) => state is "completed" or "failed" or "cancelled";
    static bool ValidId(string? id) => id is not null && Regex.IsMatch(id, @"^[A-Za-z0-9_-]{1,64}$");
    static string? CanonicalUrl(string? url) {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048 || !Uri.TryCreate(url,UriKind.Absolute,out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) ||
            (uri.Host != "www.akakce.com" && uri.Host != "akakce.com") ||
            !Regex.IsMatch(uri.AbsolutePath, @"^/[^/]+/[^/]+,\d+\.html$", RegexOptions.IgnoreCase)) return null;
        return "https://www.akakce.com" + uri.AbsolutePath;
    }
    static bool AccessAllowed() => Environment.GetEnvironmentVariable("AKAKCE_ACCESS_AUTHORIZED") == "1";
    static bool Authorized(HttpContext ctx) {
        var key = Environment.GetEnvironmentVariable("AKAKCE_PRODUCT_KEY");
        return !string.IsNullOrEmpty(key) && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(key),Encoding.UTF8.GetBytes(ctx.Request.Headers["X-Product-Key"].ToString()));
    }
    static bool WebhookConfig(out Uri? url, out string key) {
        url = null;
        key = Environment.GetEnvironmentVariable("AKAKCE_WEBHOOK_KEY") ?? "";
        return key.Length >= 32 && Uri.TryCreate(Environment.GetEnvironmentVariable("AKAKCE_WEBHOOK_URL"),UriKind.Absolute,out url)
            && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && string.IsNullOrEmpty(url.UserInfo) && string.IsNullOrEmpty(url.Fragment) &&
            Uri.CheckHostName(url.Host) == UriHostNameType.Dns && url.Host.Contains('.') && !url.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
    }
    // Atomic durable replacement; manifests and callback bodies share the mounted volume.
    static void WriteAtomic(string path, byte[] bytes) {
        string temp = path + ".tmp";
        using(var stream = new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None)) {
            stream.Write(bytes); stream.Flush(true);
        }
        File.Move(temp,path,true);
    }
    void Save(Batch batch) { batch.UpdatedAt = DateTimeOffset.UtcNow; WriteAtomic(BatchPath(batch.BatchId),JsonSerializer.SerializeToUtf8Bytes(batch,JsonOptions)); }
    void SaveControl() => WriteAtomic(ControlPath,JsonSerializer.SerializeToUtf8Bytes(control,JsonOptions));
    IResult? Check(HttpContext ctx, bool enqueue=false) {
        if (!Authorized(ctx)) return Results.Unauthorized();
        ctx.Response.Headers["Cache-Control"] = "no-store";
        if (!storageReady) return Results.Json(new {error="BATCH_STORAGE_UNAVAILABLE"},statusCode:503);
        if (enqueue && !AccessAllowed()) return Results.Json(new {error="AKAKCE_ACCESS_AUTHORIZATION_REQUIRED"},statusCode:403);
        if (enqueue && !WebhookConfig(out _,out _)) return Results.Json(new {error="WEBHOOK_NOT_CONFIGURED"},statusCode:503);
        return null;
    }
    object Summary(Batch b) {
        int Count(string s)=>b.Items.Count(i=>i.State==s);
        var finished=b.Items.All(i=>Terminal(i.State));
        string status=finished?"finished":b.Items.Any(i=>i.State=="deliveryFailed")?"deliveryFailed":
            control.PauseReason!=null?"paused":b.Items.Any(i=>i.State=="deliveryPending")?"waitingForWebhook":"running";
        return new {batchId=b.BatchId,total=b.Items.Count,status,queued=Count("queued"),processing=Count("processing"),
            completed=Count("completed"),failed=Count("failed"),deliveryPending=Count("deliveryPending"),deliveryFailed=Count("deliveryFailed"),
            cancelled=Count("cancelled"),pauseReason=control.PauseReason,resumeAfter=control.ResumeAfter,nextFetchAt=control.NextFetchAt,
            createdAt=b.CreatedAt,updatedAt=b.UpdatedAt};
    }
    public static AkakceBatchQueue Register(WebApplication app) {
        var q = new AkakceBatchQueue();
        app.MapPost("/akakce/batch", (HttpContext ctx,CancellationToken ct)=>q.Enqueue(ctx,ct));
        app.MapGet("/akakce/batch", (HttpContext ctx,int? offset,int? limit)=>q.List(ctx,offset,limit));
        app.MapGet("/akakce/batch/status",(HttpContext ctx)=>q.Status(ctx));
        app.MapGet("/akakce/batch/{id}",(HttpContext ctx,string id)=>q.Get(ctx,id));
        app.MapGet("/akakce/batch/{id}/items",(HttpContext ctx,string id,int? offset,int? limit)=>q.Items(ctx,id,offset,limit));
        app.MapPost("/akakce/batch/{id}/retry-delivery",(HttpContext ctx,string id)=>q.RetryDelivery(ctx,id));
        app.MapPost("/akakce/batch/{id}/cancel",(HttpContext ctx,string id)=>q.Cancel(ctx,id));
        app.MapPost("/akakce/batch/pause",(HttpContext ctx)=>q.SetPause(ctx,false));
        app.MapPost("/akakce/batch/resume",(HttpContext ctx)=>q.SetPause(ctx,true));
        return q;
    }
    async Task<IResult> Enqueue(HttpContext ctx,CancellationToken ct) {
        var denied=Check(ctx,true); if(denied!=null)return denied;
        if(ctx.Request.ContentLength>3*1024*1024)return Results.StatusCode(413);
        var size=ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if(size!=null&&!size.IsReadOnly)size.MaxRequestBodySize=3*1024*1024;
        BatchRequest? request;
        try { request=await JsonSerializer.DeserializeAsync<BatchRequest>(ctx.Request.Body,JsonOptions,ct); }
        catch (JsonException) { return Results.BadRequest(new {error="INVALID_JSON"}); }
        if(request==null||!ValidId(request.BatchId)||request.Items==null||request.Items.Count<1||request.Items.Count>MaxItemsPerBatch)
            return Results.BadRequest(new {error="INVALID_BATCH",maxItems=MaxItemsPerBatch});
        var seen=new HashSet<string>(StringComparer.Ordinal);
        var items=new List<Item>();
        foreach(var input in request.Items) {
            if(input==null||string.IsNullOrWhiteSpace(input.ProductId)||input.ProductId.Length>128||!seen.Add(input.ProductId))
                return Results.BadRequest(new {error="INVALID_OR_DUPLICATE_PRODUCT_ID"});
            string? url=CanonicalUrl(input.Url);
            if(url==null)return Results.BadRequest(new {error="INVALID_AKAKCE_PRODUCT_URL",productId=input.ProductId});
            items.Add(new Item{Index=items.Count,ProductId=input.ProductId,Url=url,NextAt=DateTimeOffset.UtcNow});
        }
        lock(sync) {
            if(batches.TryGetValue(request.BatchId!,out var old)) {
                if(old.Items.Count!=items.Count||!old.Items.Zip(items).All(x=>x.First.ProductId==x.Second.ProductId&&x.First.Url==x.Second.Url))
                    return Results.Conflict(new {error="BATCH_ID_CONFLICT"});
                return Results.Json(Summary(old));
            }
            if(batches.Count>=5000||batches.Values.Sum(b=>b.Items.Count(i=>!Terminal(i.State)))+items.Count>MaxOutstanding) {
                ctx.Response.Headers["Retry-After"]="300";
                return Results.Json(new {error="QUEUE_CAPACITY_REACHED",maxOutstanding=MaxOutstanding},statusCode:429);
            }
            var batch=new Batch{BatchId=request.BatchId!,CreatedAt=DateTimeOffset.UtcNow,Items=items};
            Save(batch); batches.Add(batch.BatchId,batch);
            return Results.Json(Summary(batch),statusCode:202);
        }
    }
    IResult Status(HttpContext ctx) {
        var denied=Check(ctx);if(denied!=null)return denied;
        lock(sync) return Results.Json(new {storageReady,webhookConfigured=WebhookConfig(out _,out _),accessAuthorized=AccessAllowed(),
            pauseReason=control.PauseReason,resumeAfter=control.ResumeAfter,nextFetchAt=control.NextFetchAt,
            pending=batches.Values.Sum(b=>b.Items.Count(i=>!Terminal(i.State))),
            blockedDelivery=batches.Values.Any(b=>b.Items.Any(i=>i.State=="deliveryFailed")),
            maxItemsPerBatch=MaxItemsPerBatch,maxOutstanding=MaxOutstanding});
    }
    IResult List(HttpContext ctx,int? offset,int? limit) {
        var denied=Check(ctx);if(denied!=null)return denied;
        lock(sync) return Results.Json(new {total=batches.Count,batches=batches.Values.OrderByDescending(b=>b.CreatedAt).Skip(Math.Max(0,offset??0)).Take(Math.Clamp(limit??50,1,100)).Select(Summary).ToArray()});
    }
    IResult Get(HttpContext ctx,string id) {
        var denied=Check(ctx);if(denied!=null)return denied;
        lock(sync) return batches.TryGetValue(id,out var b)?Results.Json(Summary(b)):Results.NotFound();
    }
    IResult Items(HttpContext ctx,string id,int? offset,int? limit) {
        var denied=Check(ctx);if(denied!=null)return denied;
        lock(sync) {
            if(!batches.TryGetValue(id,out var b))return Results.NotFound();
            var items=b.Items.Skip(Math.Max(0,offset??0)).Take(Math.Clamp(limit??100,1,100)).Select(i=>new {eventId=EventId(b,i),i.ProductId,i.Url,i.State,i.FetchAttempts,i.RateLimitCount,i.DeliveryAttempts,i.StatusCode,i.Error,i.CheckedAt,i.WebhookStatusCode,i.NextAt}).ToArray();
            return Results.Json(new {batchId=id,total=b.Items.Count,items});
        }
    }
    IResult Cancel(HttpContext ctx,string id) {
        var denied=Check(ctx);if(denied!=null)return denied;
        lock(sync) {
            if(!batches.TryGetValue(id,out var b))return Results.NotFound();
            foreach(var i in b.Items.Where(i=>i.State=="queued"))i.State="cancelled";
            Save(b);return Results.Json(Summary(b));
        }
    }
    IResult RetryDelivery(HttpContext ctx,string id) {
        var denied=Check(ctx);if(denied!=null)return denied;
        lock(sync) {
            if(!batches.TryGetValue(id,out var b))return Results.NotFound();
            foreach(var i in b.Items.Where(i=>i.State=="deliveryFailed")) {
                if(!File.Exists(PayloadPath(b,i)))return Results.Json(new {error="STORED_PAYLOAD_UNAVAILABLE"},statusCode:503);
                i.State="deliveryPending";i.DeliveryAttempts=0;i.NextAt=DateTimeOffset.UtcNow;
            }
            Save(b);return Results.Json(Summary(b));
        }
    }
    IResult SetPause(HttpContext ctx,bool resume) {
        var denied=Check(ctx);if(denied!=null)return denied;
        lock(sync) {
            if(resume) {
                if(!AccessAllowed())return Results.Json(new {error="AKAKCE_ACCESS_AUTHORIZATION_REQUIRED"},statusCode:403);
                if(control.ResumeAfter>DateTimeOffset.UtcNow)return Results.Conflict(new {error="PROTECTIVE_COOLDOWN",resumeAfter=control.ResumeAfter});
                control.PauseReason=null;control.ResumeAfter=null;
            } else if(control.PauseReason==null) control.PauseReason="OPERATOR_PAUSED";
            SaveControl();return Results.Json(new {pauseReason=control.PauseReason,resumeAfter=control.ResumeAfter});
        }
    }
    static string EventId(Batch b,Item i)=>b.BatchId+":"+i.Index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    void Cleanup() {
        if(DateTimeOffset.UtcNow<nextCleanup)return;
        nextCleanup=DateTimeOffset.UtcNow.AddHours(24);
        foreach(var b in batches.Values.Where(b=>b.UpdatedAt<DateTimeOffset.UtcNow.AddDays(-30)&&b.Items.All(i=>Terminal(i.State))).ToList()) {
            File.Delete(BatchPath(b.BatchId));batches.Remove(b.BatchId);
        }
    }
    public async Task RunAsync(CancellationToken ct) {
        while(!ct.IsCancellationRequested) {
            try {
                Batch? b=null;Item? i=null;bool deliver=false;
                lock(sync) {
                    if(storageReady&&WebhookConfig(out _,out _)) {
                        Cleanup();
                        // Backpressure: retain one undelivered result and never run ahead of a broken receiver.
                        var pending=batches.Values.SelectMany(b=>b.Items.Where(i=>i.State is "deliveryPending" or "deliveryFailed").Select(i=>(Batch:b,Item:i))).FirstOrDefault();
                        if(pending.Item!=null) {
                            if(pending.Item.State=="deliveryPending"&&pending.Item.NextAt<=DateTimeOffset.UtcNow) { b=pending.Batch;i=pending.Item;deliver=true; }
                        } else if(AccessAllowed()&&control.PauseReason==null&&control.NextFetchAt<=DateTimeOffset.UtcNow) {
                            var next=batches.Values.OrderBy(b=>b.CreatedAt).SelectMany(b=>b.Items.Where(i=>i.State=="queued"&&i.NextAt<=DateTimeOffset.UtcNow).Select(i=>(Batch:b,Item:i))).FirstOrDefault();
                            if(next.Item!=null) { b=next.Batch;i=next.Item;i.State="processing";Save(b); }
                        }
                    }
                }
                if(b!=null&&i!=null) { if(deliver)await Deliver(b,i,ct);else await Fetch(b,i,ct); }
                else await Task.Delay(1500,ct);
            } catch(OperationCanceledException) when(ct.IsCancellationRequested) { break; }
            catch(Exception ex) {
                // Fail closed on unexpected storage/state errors: never fetch additional pages without durable state.
                lock(sync)storageReady=false;
                Console.WriteLine("AKAKCE_BATCH_WORKER_STOPPED "+ex.GetType().Name);
                break;
            }
        }
    }
    static int RetryDelay(HttpResponseMessage response,int fallback) {
        var retry=response.Headers.RetryAfter;
        double seconds=retry?.Delta?.TotalSeconds??(retry?.Date is DateTimeOffset date?(date-DateTimeOffset.UtcNow).TotalSeconds:fallback);
        return (int)Math.Clamp(Math.Ceiling(seconds),1,int.MaxValue);
    }
    void ExtendFetchHold(DateTimeOffset time) { if(time>control.NextFetchAt)control.NextFetchAt=time; }
    void PauseProtectively(string reason,DateTimeOffset until) {
        control.PauseReason=reason;
        if(control.ResumeAfter==null||until>control.ResumeAfter)control.ResumeAfter=until;
        ExtendFetchHold(until);
    }
    async Task Fetch(Batch b,Item i,CancellationToken ct) {
        int status=503,delay=60;string? error=null,title=null,html=null;bool localRateLimit=false;
        if(b.CreatedAt<DateTimeOffset.UtcNow.AddDays(-7)) { status=408;error="QUEUE_EXPIRED"; }
        else try {
            var port=Environment.GetEnvironmentVariable("PORT")??"8080";
            var endpoint="http://127.0.0.1:"+port+"/akakce/product?url="+Uri.EscapeDataString(i.Url);
            using var request=new HttpRequestMessage(HttpMethod.Get,endpoint);
            request.Headers.TryAddWithoutValidation("X-Product-Key",Environment.GetEnvironmentVariable("AKAKCE_PRODUCT_KEY")??"");
            using var response=await reader.SendAsync(request,ct);
            status=(int)response.StatusCode;
            delay=RetryDelay(response,60);
            if(status==200||status>=400) {
                string json=await response.Content.ReadAsStringAsync(ct);
                if(!string.IsNullOrWhiteSpace(json))try {
                    using var doc=JsonDocument.Parse(json);
                    var r=doc.RootElement;
                    if(r.TryGetProperty("error",out var e)&&e.ValueKind==JsonValueKind.String)error=e.GetString();
                    if(status==200) {
                        title=r.GetProperty("title").GetString();html=r.GetProperty("html").GetString();
                        if(string.IsNullOrEmpty(html)){status=502;error="PRODUCT_HTML_MISSING";}
                    }
                }catch(JsonException) { if(status==200){status=502;error="INVALID_PRODUCT_RESPONSE";} }
                catch(KeyNotFoundException) { if(status==200){status=502;error="INVALID_PRODUCT_RESPONSE";} }
            }
            localRateLimit=status==429&&error==null;
        } catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException) { status=503;error="LOCAL_READER_UNAVAILABLE"; }
        var now=DateTimeOffset.UtcNow;
        lock(sync) {
            ExtendFetchHold(now.AddSeconds(10));
            if(!localRateLimit)i.FetchAttempts++;
            if(status==429) {
                i.RateLimitCount++;
                ExtendFetchHold(now.AddSeconds(delay));
                if(delay>=86400)PauseProtectively("PROTECTIVE_COOLDOWN",now.AddSeconds(delay));
                if(localRateLimit||i.FetchAttempts<MaxFetchAttempts) {
                    i.State="queued";i.NextAt=now.AddSeconds(delay);SaveControl();Save(b);return;
                }
            }
            bool protective=status is 401 or 403 or 451||error=="ROBOTS_UNAVAILABLE"||
                (error!=null&&Regex.IsMatch(error,@"^Akakce HTTP 3\d\d$"));
            if(protective)PauseProtectively(error??("HTTP_"+status),now.AddHours(24));
            bool transient=status>=500&&!protective;
            if(transient&&i.FetchAttempts<MaxFetchAttempts) {
                delay=Math.Max(delay,60*(1<<Math.Min(3,i.FetchAttempts-1)));
                ExtendFetchHold(now.AddSeconds(delay));i.State="queued";i.NextAt=now.AddSeconds(delay);SaveControl();Save(b);return;
            }
            if(status!=200) { html=null;title=null;error??="HTTP_"+status; }
            // Persist the protective hold before the result so it survives container restart.
            SaveControl();
            var body=JsonSerializer.SerializeToUtf8Bytes(new {eventId=EventId(b,i),batchId=b.BatchId,productId=i.ProductId,url=i.Url,
                statusCode=status,title,html,checkedAt=now,error,fetchAttempts=i.FetchAttempts},JsonOptions);
            WriteAtomic(PayloadPath(b,i),body);
            i.StatusCode=status;i.Error=error;i.CheckedAt=now;i.State="deliveryPending";i.NextAt=now;Save(b);
        }
    }
    async Task Deliver(Batch b,Item i,CancellationToken ct) {
        if(!WebhookConfig(out var destination,out var key))return;
        byte[] body;
        lock(sync) {
            if(i.DeliveryAttempts>=MaxDeliveryAttempts) { i.State="deliveryFailed";Save(b);return; }
            body=File.ReadAllBytes(PayloadPath(b,i));
            i.DeliveryAttempts++;Save(b);
        }
        int? code=null;int delay=60;bool success=false;bool retryable=true;
        try {
            var timestamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            using var hmac=new HMACSHA256(Encoding.UTF8.GetBytes(key));
            byte[] prefix=Encoding.UTF8.GetBytes(timestamp+".");
            hmac.TransformBlock(prefix,0,prefix.Length,prefix,0);
            hmac.TransformFinalBlock(body,0,body.Length);
            string signature="sha256="+Convert.ToHexString(hmac.Hash!).ToLowerInvariant();
            using var req=new HttpRequestMessage(HttpMethod.Post,destination);
            req.Headers.TryAddWithoutValidation("X-Webhook-Timestamp",timestamp);
            req.Headers.TryAddWithoutValidation("X-Webhook-Signature",signature);
            req.Headers.TryAddWithoutValidation("X-Webhook-Event-Id",EventId(b,i));
            req.Content=new ByteArrayContent(body);req.Content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            using var response=await webhook.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
            code=(int)response.StatusCode;success=response.IsSuccessStatusCode;delay=RetryDelay(response,60);
            retryable=code==429||code>=500;
        }catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
         catch(Exception ex)when(ex is HttpRequestException or OperationCanceledException){retryable=true;}
        lock(sync) {
            i.WebhookStatusCode=code;
            if(success) {
                i.State=i.StatusCode==200?"completed":"failed";
                Save(b);File.Delete(PayloadPath(b,i));return;
            }
            if(!retryable||i.DeliveryAttempts>=MaxDeliveryAttempts)i.State="deliveryFailed";
            else { i.State="deliveryPending";i.NextAt=DateTimeOffset.UtcNow.AddSeconds(Math.Max(delay,Math.Min(3600,60*(1<<Math.Min(6,i.DeliveryAttempts-1))))); }
            Save(b);
        }
    }
}
