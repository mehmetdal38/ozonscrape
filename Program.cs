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
var researchWorker = RunResearchWorker(app.Lifetime.ApplicationStopping);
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
await researchWorker;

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
    Console.WriteLine("RESEARCH_WORKER_STARTED");
    while(!ct.IsCancellationRequested)
    {
        string? lease=null;
        JObject? p=null;
        long wait=10000;
        try
        {
            var claim=await Bridge("claim");
            if(claim.Value<bool?>("paused")==true||claim.Value<bool?>("idle")==true){wait=30000;}
            else if(claim.Value<bool?>("waiting")==true){wait=Math.Clamp((claim.Value<long?>("next")??Now()+10000)-Now(),10000,60000);}
            else if(claim.Value<bool?>("busy")==true){wait=10000;}
            else
            {
                lease=claim.Value<string>("lease")??throw new InvalidOperationException("Lease missing");
                p=claim["product"] as JObject??throw new InvalidOperationException("Product missing");
                var sku=p["Sku"]?.ToString()??"";
                var q=(p["PreparedQueries"] as JArray)?.FirstOrDefault()?.Value<string>();
                if(string.IsNullOrWhiteSpace(q))
                {
                    var translation=await Bridge("translate",lease);
                    q=(translation["data"]?["queries"] as JArray)?.FirstOrDefault()?.Value<string>()?.Trim();
                    if(string.IsNullOrWhiteSpace(q)||q.Length>200)throw new InvalidOperationException("Invalid first Groq query");
                    p["QueryIndex"]=0;
                    Clear(p,"ResearchCandidates","ResearchBest");
                }
                p["PreparedQueries"]=new JArray(q);
                p["AkakceStatus"]="Pending";
                Clear(p,"AkakceError","ResearchRetryAt");
                int index=p.Value<int?>("QueryIndex")??0;
                if(index==0)
                {
                    await Bridge("checkpoint",lease,p);
                    var cached=p["ResearchCandidates"] as JObject;
                    if(cached?.Value<string>("query")!=q||cached["items"] is not JArray)
                    {
                        using var response=await client.GetAsync(localUrl+"/akakce/search?q="+Uri.EscapeDataString(q),ct);
                        var a=await Read(response,"Akakce");
                        consecutiveMissingLists=0;
                        if(a["candidates"] is not JArray source)throw new InvalidOperationException("Akakce candidates missing");
                        var candidates=new JArray();
                        foreach(var x in source.OfType<JObject>().Take(20))
                        {
                            if(string.IsNullOrWhiteSpace(x.Value<string>("name"))||x.Value<decimal?>("price") is not >0||string.IsNullOrWhiteSpace(x["code"]?.ToString()))continue;
                            candidates.Add(new JObject{
                                ["code"]=x["code"]?.DeepClone(),["name"]=x.Value<string>("name"),
                                ["brand"]=x.Value<string>("brand"),["price"]=x.Value<decimal>("price"),
                                ["url"]=SafeHttps(x["url"],true),["imageUrl"]=SafeHttps(x["imageUrl"])
                            });
                        }
                        p["ResearchCandidates"]=new JObject{{"query",q},{"items",candidates}};
                        var interval=(long)Math.Ceiling(Math.Clamp(a.Value<double?>("minIntervalSeconds")??10,10,86400)*1000);
                        await Bridge("checkpoint",lease,p,cooldownMs:interval);
                    }
                    var c=(JArray)p["ResearchCandidates"]!["items"]!;
                    var responseMatch=await Bridge("match",lease);
                    if(responseMatch["data"]?["matches"] is not JArray matches)throw new InvalidOperationException("Groq matches missing");
                    JObject? best=null;
                    var trace=new JArray();
                    foreach(var m in matches.OfType<JObject>())
                    {
                        var x=c.OfType<JObject>().FirstOrDefault(v=>v["code"]?.ToString()==m["code"]?.ToString());
                        var score=m.Value<double?>("score")??0;
                        if(x==null||!double.IsFinite(score)||score<0||score>100)continue;
                        var reason=m.Value<string>("reason")??"";
                        if(reason.Length>250)reason=reason[..250];
                        trace.Add(new JObject{{"code",x["code"]?.DeepClone()},{"score",score},{"matched",m.Value<bool?>("matched")==true},{"reason",reason}});
                        if(m.Value<bool?>("matched")!=true||score<95)continue;
                        var direct=SafeHttps(x["url"],true);
                        if(direct==null||!Uri.TryCreate(direct,UriKind.Absolute,out var directUri)||!directUri.AbsolutePath.EndsWith(","+x["code"]?.ToString()+".html",StringComparison.OrdinalIgnoreCase))continue;
                        if(best==null||x.Value<decimal>("price")<best.Value<decimal>("price")||(x.Value<decimal>("price")==best.Value<decimal>("price")&&score>best.Value<double>("score")))
                        {
                            best=(JObject)x.DeepClone();
                            best["score"]=score;best["reason"]=reason;best["query"]=q;
                        }
                    }
                    p["ResearchTrace"]=new JObject{{"query",q},{"candidates",c.Count},{"matches",trace}};
                    if(best!=null)p["ResearchBest"]=best;
                    p["QueryIndex"]=1;
                }
                // Existing partially processed rows have already tested their first query.
                // Preserve a valid match found before this migration, without issuing further searches.
                var hit=p["ResearchBest"] as JObject;
                var hitScore=hit?.Value<double?>("score")??0;
                var hitUrl=SafeHttps(hit?["url"],true);
                bool matched=hit!=null&&hitScore>=95&&hitScore<=100&&hit.Value<decimal?>("price") is >0&&hitUrl!=null&&Uri.TryCreate(hitUrl,UriKind.Absolute,out var hitUri)&&hitUri.AbsolutePath.EndsWith(","+hit["code"]?.ToString()+".html",StringComparison.OrdinalIgnoreCase);
                p["AkakceStatus"]=matched?"Matched":"NoMatch";
                p["IsMatched"]=matched;p["IsAkakceChecked"]=true;
                p["AkakceCheckedAt"]=DateTimeOffset.UtcNow.ToString("o");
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
                await Bridge("finish",lease,p,new JObject{{"step","matched"},{"status",p.Value<string>("AkakceStatus")},{"price",p["AkakcePrice"]?.DeepClone()},{"queries",1}});
                Console.WriteLine("RESEARCH_WORKER_RESULT "+sku+" "+p.Value<string>("AkakceStatus")+" score="+(p["MatchScore"]?.ToString()??"-"));
                lease=null;
            }
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
        catch(Exception ex)
        {
            var delay=Backoff(ex);
            bool missingList=p!=null&&ex is HttpRequestException&&ex.Message=="Akakce: PRODUCT_LIST_MISSING";
            if(missingList)consecutiveMissingLists++;else consecutiveMissingLists=0;
            // An isolated parser failure is product-specific. Repeated failures keep the full backoff.
            long globalDelay=missingList&&consecutiveMissingLists==1?Math.Min(delay,60000):delay;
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
            wait=Math.Min(globalDelay,60000);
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
