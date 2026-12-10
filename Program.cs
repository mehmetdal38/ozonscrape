using System.Net;
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:" + (Environment.GetEnvironmentVariable("PORT") ?? "8080"));
var app = builder.Build();
app.MapGet("/", () => Results.Json(new { service = "OzonResearch connectivity probe", status = "ready" }));
app.MapGet("/health", () => Results.Ok());
app.MapPost("/test", async (HttpRequest req, CancellationToken ct) => {
    var key = Environment.GetEnvironmentVariable("PROBE_KEY");
    if (string.IsNullOrEmpty(key) || req.Headers["X-Probe-Key"].ToString() != key) return Results.Unauthorized();
    return Results.Json(await RunProbe(ct));
});
if (Environment.GetEnvironmentVariable("PROBE_ON_START") == "1") {
    var result = await RunProbe(CancellationToken.None);
    Console.WriteLine("PROBE_RESULT " + System.Text.Json.JsonSerializer.Serialize(result));
}
app.Run();

static async Task<object> RunProbe(CancellationToken ct) {
    using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
    using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    async Task<object> Check(string target, HttpMethod method, string url) {
        try {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "OzonResearch-ConnectivityTest/1.0");
            request.Headers.TryAddWithoutValidation("Accept", target == "Ozon" ? "application/json" : "text/html");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return new { target, status = (int)response.StatusCode, httpVersion = response.Version.ToString(), location = response.Headers.Location?.ToString() };
        } catch (Exception ex) { return new { target, error = ex.GetType().Name, message = ex.Message }; }
    }
    var ozon = await Check("Ozon", HttpMethod.Post, "https://www.ozon.ru/api/entrypoint-api.bx/page/json/v2?url=" + Uri.EscapeDataString("/highlight/tovary-iz-turtsii-935137/"));
    var akakce = await Check("Akakce", HttpMethod.Get, "https://www.akakce.com/arama/?q=Mustela");
    return new { ozon, akakce };
}
