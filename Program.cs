using BtlMcp;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(_ =>
{
    var http = new HttpClient { BaseAddress = new Uri("https://brunswicktoollibrary.myturn.com"), Timeout = TimeSpan.FromSeconds(30) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("btl-mcp/1.0 (catalogue search)");
    return new Catalogue(http);
});
builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<Tools>();

var app = builder.Build();
_ = app.Services.GetRequiredService<Catalogue>().GetAll(default); // warm the cache; first crawl takes ~1 min
app.MapMcp("/mcp");
app.MapGet("/healthz", () => "ok");
app.Run($"http://0.0.0.0:{Environment.GetEnvironmentVariable("PORT") ?? "3000"}");
