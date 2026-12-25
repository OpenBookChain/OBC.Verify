using Microsoft.AspNetCore.HttpOverrides;
using OBC.Verify.Web.Components;
using OBC.Verify.Web.Models;
using OBC.Verify.Web.Services;
using OBC.Verify.Web.Services.Fetching;
using OBC.Verify.Web.Services.Solana;
using OBC.Verify.Web.Services.Standard;

var builder = WebApplication.CreateBuilder(args);

// Off-chain documents are downloaded from URLs found on-chain, so only through the SSRF-safe fetcher.
builder.Services.AddSingleton(new SafeFetchOptions());
builder.Services.AddHttpClient<IDocumentFetcher, SafeHttpFetcher>()
    .ConfigurePrimaryHttpMessageHandler(SafeHttpFetcher.CreateHandler);
builder.Services.AddSingleton<ISolanaReaderFactory, SolnetSolanaReaderFactory>();
builder.Services.AddSingleton(builder.Configuration.GetSection("Verification:ChainScan").Get<ChainScanOptions>() ?? new ChainScanOptions());
builder.Services.AddSingleton<BatchTransactionCache>(); // shared, so a batch read once is not read again
builder.Services.AddScoped<VerificationService>();
var auditOptions = builder.Configuration.GetSection("Verification:Audit").Get<PeriodAuditOptions>() ?? new PeriodAuditOptions();
builder.Services.AddSingleton(auditOptions);
builder.Services.AddSingleton(new PeriodAuditGate(auditOptions)); // one RPC rate limit and audit slot pool per server
builder.Services.AddScoped<PeriodAuditService>();

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

// Configure the HTTP request pipeline.
// nginx terminates TLS on the same host. Without the original scheme, every request looks like http and gets no HSTS header.
// Only loopback proxies are trusted (the default).
app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedProto });
if (!app.Environment.IsDevelopment())
{
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .Add(endpoint =>
    {
        // Razor pages only accept GET and POST; uptime monitors send HEAD.
        var methods = endpoint.Metadata.OfType<HttpMethodMetadata>().LastOrDefault();
        if (methods is not null && methods.HttpMethods.Contains(HttpMethods.Get) && !methods.HttpMethods.Contains(HttpMethods.Head))
        {
            endpoint.Metadata.Add(new HttpMethodMetadata([.. methods.HttpMethods, HttpMethods.Head]));
        }
    });

app.Run();
