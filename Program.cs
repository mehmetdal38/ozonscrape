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
await app.StartAsync();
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
    bool IsAuthorized(HttpContext ctx) {
        var key = Environment.GetEnvironmentVariable("AKAKCE_SERVICE_KEY");
        var given = ctx.Request.Headers["X-Research-Key"].ToString();
        return !string.IsNullOrEmpty(key) && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(given));
    }
    bool AccessAllowed() => Environment.GetEnvironmentVariable("AKAKCE_ACCESS_AUTHORIZED") == "1";
    app.MapGet("/akakce/status", (HttpContext ctx) => {
        if (!IsAuthorized(ctx)) return Results.Unauthorized();
        return Results.Json(new { service = "akakce", authorized = AccessAllowed(), minIntervalSeconds = intervalSeconds, direct = true });
    });
    app.MapGet("/akakce/search", async Task<IResult> (HttpContext ctx, string? q, CancellationToken ct) => {
        if (!IsAuthorized(ctx)) return Results.Unauthorized();
        if (!AccessAllowed()) return Results.Json(new { error = "AKAKCE_ACCESS_AUTHORIZATION_REQUIRED" }, statusCode: 403);
        if (string.IsNullOrWhiteSpace(q) || q.Length > 200) return Results.BadRequest(new { error = "Invalid query" });
        if (!await gate.WaitAsync(0, ct)) {
            ctx.Response.Headers["Retry-After"] = Math.Ceiling(intervalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.StatusCode(429);
        }
        try {
            if (nextAllowed > DateTimeOffset.UtcNow) {
                ctx.Response.Headers["Retry-After"] = Math.Max(1, (int)Math.Ceiling((nextAllowed-DateTimeOffset.UtcNow).TotalSeconds)).ToString();
                return Results.StatusCode(429);
            }
            var path = "/arama/?q=" + Uri.EscapeDataString(q.Trim());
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
            using var response = await client.GetAsync("https://www.akakce.com" + path, ct);
            int status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode) {
                if (status == 429) {
                    var retry = response.Headers.RetryAfter;
                    var delay = retry?.Delta ?? (retry?.Date is DateTimeOffset date ? date-DateTimeOffset.UtcNow : TimeSpan.FromMinutes(15));
                    nextAllowed = DateTimeOffset.UtcNow.AddSeconds(Math.Max(Math.Max(60,intervalSeconds),delay.TotalSeconds));
                    ctx.Response.Headers["Retry-After"] = Math.Ceiling(Math.Max(Math.Max(60,intervalSeconds),delay.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                } else if (status is 401 or 403 or 451 || status is >=300 and <400) {
                    nextAllowed = DateTimeOffset.UtcNow.AddHours(24);
                }
                return Results.Json(new { error = "Akakce HTTP " + status }, statusCode: status is >=400 and <=599 ? status : 503);
            }
            var html = await response.Content.ReadAsStringAsync(ct);
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var title = doc.DocumentNode.SelectSingleNode("//title")?.InnerText ?? "";
            if (new[]{"captcha","access denied","challenge","just a moment","verify","robot"}.Any(x=>title.Contains(x,StringComparison.OrdinalIgnoreCase))) {
                nextAllowed = DateTimeOffset.UtcNow.AddHours(24);
                return Results.Json(new { error = "AKAKCE_ACCESS_CHALLENGE" }, statusCode:403);
            }
            var node = doc.DocumentNode.SelectSingleNode("//astro-island[contains(@component-url,'SearchWrapper')]");
            if (node == null) return Results.Json(new { error = "SEARCH_FORMAT_CHANGED" }, statusCode:502);
            var props = JObject.Parse(HtmlEntity.DeEntitize(node.GetAttributeValue("props","")));
            var decoded = DecodeAstro(new JArray(0,props));
            var products = decoded.SelectToken("searchData.productList.products") as JArray;
            if (products == null) return Results.Json(new { error = "PRODUCT_LIST_MISSING" },statusCode:502);
            string? SafeUrl(string? input, bool product) {
                if (string.IsNullOrWhiteSpace(input) || !Uri.TryCreate(new Uri("https://www.akakce.com"), input, out var u) || u.Scheme!="https") return null;
                if (product && u.Host!="www.akakce.com" && u.Host!="akakce.com") return null;
                return u.AbsoluteUri;
            }
            var found = products.Select(x=>new {
                code=x.Value<long?>("code")??0,
                name=x.Value<string>("name"),
                brand=x.Value<string>("mkName"),
                price=x.Value<decimal?>("price")??0,
                url=SafeUrl(x.Value<string>("url"),true),
                imageUrl=SafeUrl(x.Value<string>("imageUrl"),false)
            }).Where(x=>x.code>0&&x.price>0&&!string.IsNullOrWhiteSpace(x.name))
                .OrderBy(x=>x.price).Take(20).ToList();
            return Results.Json(new { candidates=found, count=found.Count, minIntervalSeconds=intervalSeconds });
        } catch (OperationCanceledException) { return Results.Json(new { error="REQUEST_TIMEOUT" },statusCode:503); }
          catch (Exception ex) { Console.WriteLine("AKAKCE_SEARCH_ERROR "+ex.GetType().Name); return Results.Json(new { error="SEARCH_FAILED" },statusCode:502); }
        finally { gate.Release(); }
    });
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
