using System.Text.Json.Nodes;
using System.Diagnostics.Metrics;

static class Runtime
{
    static readonly Meter Meter = new("K2cmdb");
    static long calls,failures;
    public static string Metrics()=>$"k2_http_requests_total {Interlocked.Read(ref calls)}\nk2_http_errors_total {Interlocked.Read(ref failures)}\n";
    static readonly Counter<long> Requests = Meter.CreateCounter<long>("requests");
    static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("duration_ms");
    public static readonly Counter<long> Operations = Meter.CreateCounter<long>("operations");
    public static WebApplicationBuilder Start(string[] args, int port)
    {
        var b = WebApplication.CreateBuilder(args);
        if (b.Configuration["urls"] == null) b.WebHost.UseUrls($"http://127.0.0.1:{port}");
        b.Logging.ClearProviders().AddJsonConsole();
        b.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(
            o => o.LogToStandardErrorThreshold = LogLevel.Error);
        b.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Critical);
        b.Logging.AddFilter("System.Net.Http", LogLevel.Critical);
        b.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.DictionaryKeyPolicy = null);
        b.Services.AddHttpClient("backend", c => c.Timeout = TimeSpan.FromSeconds(25))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        return b;
    }

    public static void Setup(WebApplication app)
    {
        var c = app.Configuration;
        if(c["DebugLogging:Level"] is not (null or "Basic" or "Verbose"))
            throw new InvalidOperationException("DebugLogging:Level must be Basic or Verbose");
        var verboseUntil = DateTimeOffset.UtcNow.AddMinutes(15);
        if (app.Environment.IsProduction() && !c.GetValue<bool>("Logging:CollectorEnabled"))
            throw new InvalidOperationException("Configure external log delivery and set Logging__CollectorEnabled=true");
        app.Use(async (ctx,next) =>
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            ctx.Response.Headers.CacheControl = "no-store";
            try { await next(); }
            catch (Exception err) when (!ctx.Response.HasStarted)
            {
                int status = err switch {
                    Fault f => f.Status, BadHttpRequestException or System.Text.Json.JsonException => 400,
                    HttpRequestException or TaskCanceledException => 503, _ => 500 };
                app.Logger.LogWarning("Request {RequestId} failed {Status} {ErrorType}",ctx.TraceIdentifier,status,err.GetType().Name);
                ctx.Response.StatusCode = status;
                await ctx.Response.WriteAsJsonAsync(new {status, title = err is Fault ? err.Message : "Ошибка обработки запроса", requestId=ctx.TraceIdentifier});
            }
            finally
            {
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Interlocked.Increment(ref calls);
                if(ctx.Response.StatusCode>=400)Interlocked.Increment(ref failures);
                var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unknown";
                Requests.Add(1,new KeyValuePair<string,object?>("status",ctx.Response.StatusCode));
                Duration.Record(elapsed);
                if(c.GetValue<bool>("DebugLogging:Enabled"))
                {
                    app.Logger.LogInformation("HTTP {Route} {Status} {ElapsedMs} {RequestId}",route,ctx.Response.StatusCode,elapsed,ctx.TraceIdentifier);
                    if(c["DebugLogging:Level"]=="Verbose" && DateTimeOffset.UtcNow<verboseUntil)
                        app.Logger.LogInformation("HTTP {Method} bytes {Length} response {ContentType}",ctx.Request.Method,ctx.Request.ContentLength,ctx.Response.ContentType);
                }
            }
        });
        app.MapGet("/health", () => new { status="ok" });
    }
}

sealed class Fault(int status,string message): Exception(message)
{
    public int Status => status;
}

static class JsonFields
{
    public static string S(this JsonNode? node,string field) => node?[field]?.ToString() ?? "";
    public static bool Yes(this JsonNode? node,string field) => bool.TryParse(node.S(field),out var b) && b;
    public static IEnumerable<JsonObject> Rows(this JsonNode? node,string field) =>
        node?[field] is JsonArray a ? a.OfType<JsonObject>() : [];
    public static JsonObject Copy(this JsonObject node) => (JsonObject)node.DeepClone();
    public static JsonObject Obj(this JsonNode? node) => node as JsonObject ?? throw new Fault(422,"Ожидался объект");
}
