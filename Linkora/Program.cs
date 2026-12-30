using Linkora.Repositories;
using Linkora.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient();
builder.Services.AddMemoryCache();

builder.Services.AddScoped<ICategoryRepository, CategoryRepository>();
builder.Services.AddScoped<IAddressRepository, AddressRepository>();
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IProductRepository, ProductRepository>();
builder.Services.AddScoped<IMessageRepository, MessageRepository>();
builder.Services.AddScoped<IReportRepository, ReportRepository>();
builder.Services.AddScoped<ISubscriptionRepository, SubscriptionRepository>();
builder.Services.AddScoped<INotificationRepository, NotificationRepository>();
builder.Services.AddScoped<INotificationPreferencesRepository, NotificationPreferencesRepository>();
builder.Services.AddScoped<ISupportRepository, SupportRepository>();
builder.Services.AddScoped<IFavouriteRepository, FavouriteRepository>();
builder.Services.AddScoped<IReviewRepository, ReviewRepository>();
builder.Services.AddScoped<ISellerRepository, SellerRepository>();
builder.Services.AddScoped<IPaymentRepository, PaymentRepository>();
builder.Services.AddScoped<ISelectOptionRepository, SelectOptionRepository>();
builder.Services.AddScoped<ICompareRepository, CompareRepository>();
builder.Services.AddScoped<IAdminRepository, AdminRepository>();
builder.Services.AddScoped<IUserSessionRepository, UserSessionRepository>();
builder.Services.AddScoped<IPromotionRepository, PromotionRepository>();
builder.Services.AddScoped<IPointsRepository, PointsRepository>();
builder.Services.AddScoped<IPointsLedgerRepository, PointsLedgerRepository>();
builder.Services.AddScoped<IUserStatsRepository, UserStatsRepository>();
builder.Services.AddScoped<IParcelLockerRepository, ParcelLockerRepository>();
builder.Services.AddScoped<IShippingTariffRepository, ShippingTariffRepository>();
builder.Services.AddScoped<IShipmentRepository, ShipmentRepository>();

builder.Services.AddScoped<IListingImportService, ListingImportService>();
builder.Services.AddScoped<IPromotionPricingService, PromotionPricingService>();
builder.Services.AddScoped<IGeocodingService, GoogleGeocodingService>();
builder.Services.AddScoped<IAdminService, AdminService>(); 
builder.Services.AddScoped<INotificationRealTimeSender, SignalRNotificationSender>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<IEmailService, SmtpEmailService>();
builder.Services.AddScoped<IMaksekeskusService, MaksekeskusService>();
builder.Services.AddScoped<IPasswordHasher, PasswordHasher>();
builder.Services.AddScoped<IOmnivaService, OmnivaService>();
builder.Services.AddScoped<IShippingService, ShippingService>();
builder.Services.AddScoped<IMediaStorageService, MediaStorageService>();
builder.Services.AddHostedService<PointsLedgerPromotionService>();
builder.Services.AddHostedService<ArchiveOldProductsService>();
builder.Services.AddHostedService<EmailQueueBackgroundService>();
builder.Services.AddHostedService<ShipmentRegistrationRetryService>();
builder.Services.AddHostedService<ShipmentTrackingSyncService>();
builder.Services.AddHostedService<ShipmentHandoverExpiryService>();
builder.Services.AddHostedService<ShipmentAcceptanceExpiryService>();
builder.Services.AddHostedService<ParcelLockerSyncService>();
// ONE-TIME MIGRATION: converts legacy JPEG/PNG/BMP images already on the
// server to WebP and rewrites DB paths. Uncomment to run once, then comment
// back out and restart so it does not run on every boot.
builder.Services.AddHostedService<LegacyImageMigrationService>();
builder.Services.AddSingleton<SitemapService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SitemapService>());
builder.Services.AddSingleton<IEmailQueue, EmailQueue>();
builder.Services.AddSignalR();

builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = 52_428_800;
});

builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.MaxRequestBodySize = 52_428_800;
});

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "RequestVerificationToken";
});

builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
});

builder.Services.AddAuthentication("Cookies")
    .AddCookie("Cookies", options =>
    {
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/Account/Login";
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    })
    .AddGoogle("Google", options =>
    {
        options.ClientId = builder.Configuration["Authentication:Google:ClientId"]!;
        options.ClientSecret = builder.Configuration["Authentication:Google:ClientSecret"]!;
        options.CallbackPath = "/Account/GoogleCallback";
        options.Scope.Add("email");
        options.Scope.Add("profile");
        options.SignInScheme = "Cookies";
    });

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));
    options.AddPolicy("public-api", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("chat", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? context.Connection.RemoteIpAddress?.ToString()
            ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

builder.Host.UseSerilog((context, services, config) =>
{
    config
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.File(
            path: "logs/linkora-.log",
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 14,
            outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
});
try
{
    Log.Information("Starting Linkora");
    var app = builder.Build();

    app.UseForwardedHeaders(new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor |
                           ForwardedHeaders.XForwardedProto |
                           ForwardedHeaders.XForwardedHost
    });
    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Home/Error");
        app.UseHsts();
    }
    app.MapControllerRoute(
        name: "terms",
        pattern: "terms",
        defaults: new { controller = "Home", action = "Terms" });
    app.MapControllerRoute(
        name: "referral",
        pattern: "r/{code}",
        defaults: new { controller = "Account", action = "Ref" });
    app.UseHttpsRedirection();
    app.UseStaticFiles(new StaticFileOptions
    {
        OnPrepareResponse = ctx =>
        {
            var name = ctx.File.Name;
            var requestPath = ctx.Context.Request.Path;
            // Migrated images can retain old JPEG/PNG responses in browsers.
            // Always revalidate these user-content files instead of relying on
            // heuristic caching; thumbnail URLs also carry a file version.
            if (requestPath.StartsWithSegments("/img/products") || requestPath.StartsWithSegments("/img/avatars"))
                ctx.Context.Response.Headers.CacheControl = "no-cache";
            if (name.StartsWith("sitemap", StringComparison.OrdinalIgnoreCase) || name.Equals("robots.txt", StringComparison.OrdinalIgnoreCase))
                ctx.Context.Response.Headers.CacheControl = "no-cache";
            if (name.StartsWith("sitemap", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                ctx.Context.Response.ContentType = "application/xml; charset=utf-8";
        }
    });

    app.UseRouting();
    app.UseAuthentication();
    app.UseRateLimiter();
    app.UseAuthorization();
    app.MapHub<Linkora.Hubs.MessageHub>("/hubs/messages").RequireRateLimiting("chat");

    app.MapControllerRoute(
        name: "default",
        pattern: "{controller=Home}/{action=Index}/{id?}");

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Linkora terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}