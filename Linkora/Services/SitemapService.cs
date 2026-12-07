using Linkora.Repositories;
using System.Globalization;
using System.Xml.Linq;

namespace Linkora.Services
{
    public class SitemapService : BackgroundService
    {
        private static readonly XNamespace SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";
        private const int MaxUrlsPerFile = 50_000;

        private readonly ILogger<SitemapService> _logger;
        private readonly IServiceScopeFactory _serviceScopeFactory;
        private readonly IWebHostEnvironment _environment;
        private readonly IConfiguration _configuration;
        private readonly TimeSpan _interval = TimeSpan.FromHours(6);

        public SitemapService(ILogger<SitemapService> logger, IServiceScopeFactory serviceScopeFactory, IWebHostEnvironment environment, IConfiguration configuration)
        {
            _logger = logger;
            _serviceScopeFactory = serviceScopeFactory;
            _environment = environment;
            _configuration = configuration;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("SitemapService started");

            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = _interval;
                try
                {
                    await GenerateAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error generating sitemap");
                    delay = TimeSpan.FromMinutes(5);
                }

                await Task.Delay(delay, stoppingToken);
            }
        }

        private async Task GenerateAsync(CancellationToken stoppingToken)
        {
            var baseUrl = _configuration["PublicBaseUrl"]?.TrimEnd('/');
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                _logger.LogWarning("PublicBaseUrl is not configured. Sitemap generation skipped.");
                return;
            }

            if (string.IsNullOrWhiteSpace(_environment.WebRootPath))
            {
                _logger.LogWarning("WebRootPath is not available. Sitemap generation skipped.");
                return;
            }

            using var scope = _serviceScopeFactory.CreateScope();
            var productRepository = scope.ServiceProvider.GetRequiredService<IProductRepository>();
            var categoryRepository = scope.ServiceProvider.GetRequiredService<ICategoryRepository>();
            var sellerRepository = scope.ServiceProvider.GetRequiredService<ISellerRepository>();

            var urls = new List<(string Loc, DateTime? LastMod, string ChangeFreq, double Priority)>
            {
                ($"{baseUrl}/", null, "daily", 1.0),
                ($"{baseUrl}/terms", null, "monthly", 0.3)
            };

            foreach (var category in await categoryRepository.GetAllAsync())
                urls.Add(($"{baseUrl}/Category/Index/{category.Id}", null, "daily", 0.8));

            foreach (var (id, createdAt) in await productRepository.GetActiveForSitemapAsync())
                urls.Add(($"{baseUrl}/Product/Details/{id}", createdAt, "weekly", 0.7));

            foreach (var sellerId in await sellerRepository.GetActiveSellerIdsAsync())
                urls.Add(($"{baseUrl}/Seller/Index/{sellerId}", null, "weekly", 0.6));

            Directory.CreateDirectory(_environment.WebRootPath);
            await WriteAtomicallyAsync(Path.Combine(_environment.WebRootPath, "robots.txt"), BuildRobotsTxt(baseUrl), stoppingToken);

            if (urls.Count <= MaxUrlsPerFile)
            {
                await WriteAtomicallyAsync(Path.Combine(_environment.WebRootPath, "sitemap.xml"), BuildUrlSet(urls), stoppingToken);
                DeleteStaleChunkFiles(_environment.WebRootPath, keepCount: 0);
                _logger.LogInformation("Sitemap generated: {Count} URLs in sitemap.xml", urls.Count);
                return;
            }

            var chunks = urls.Chunk(MaxUrlsPerFile).ToList();
            for (var i = 0; i < chunks.Count; i++)
                await WriteAtomicallyAsync(Path.Combine(_environment.WebRootPath, $"sitemap-{i + 1}.xml"), BuildUrlSet(chunks[i]), stoppingToken);

            var index = new XDocument(
                new XDeclaration("1.0", "UTF-8", null),
                new XElement(SitemapNs + "sitemapindex",
                    chunks.Select((_, i) => new XElement(SitemapNs + "sitemap",
                        new XElement(SitemapNs + "loc", $"{baseUrl}/sitemap-{i + 1}.xml"),
                        new XElement(SitemapNs + "lastmod", DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))));

            await WriteAtomicallyAsync(Path.Combine(_environment.WebRootPath, "sitemap.xml"), index, stoppingToken);
            DeleteStaleChunkFiles(_environment.WebRootPath, keepCount: chunks.Count);
            _logger.LogInformation("Sitemap index generated: {Count} URLs in {Files} files", urls.Count, chunks.Count);
        }

        private static XDocument BuildUrlSet(IEnumerable<(string Loc, DateTime? LastMod, string ChangeFreq, double Priority)> urls)
        {
            var elements = urls.Select(u =>
            {
                var element = new XElement(SitemapNs + "url",
                    new XElement(SitemapNs + "loc", u.Loc));
                if (u.LastMod.HasValue)
                    element.Add(new XElement(SitemapNs + "lastmod", u.LastMod.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                element.Add(new XElement(SitemapNs + "changefreq", u.ChangeFreq));
                element.Add(new XElement(SitemapNs + "priority", u.Priority.ToString("0.0", CultureInfo.InvariantCulture)));
                return element;
            });

            return new XDocument(
                new XDeclaration("1.0", "UTF-8", null),
                new XElement(SitemapNs + "urlset", elements));
        }

        private static string BuildRobotsTxt(string baseUrl) => $"""
            User-agent: *
            Disallow: /Admin/
            Disallow: /Account/
            Disallow: /Api/
            Disallow: /Product/My
            Disallow: /Product/Create
            Disallow: /Product/Edit
            Disallow: /r/

            Sitemap: {baseUrl}/sitemap.xml
            """;

        private static async Task WriteAtomicallyAsync(string path, XDocument document, CancellationToken stoppingToken)
        {
            var tempPath = path + ".tmp";
            await using (var stream = File.Create(tempPath))
            {
                await document.SaveAsync(stream, SaveOptions.None, stoppingToken);
            }
            File.Move(tempPath, path, overwrite: true);
        }

        private static async Task WriteAtomicallyAsync(string path, string content, CancellationToken stoppingToken)
        {
            var tempPath = path + ".tmp";
            await File.WriteAllTextAsync(tempPath, content, stoppingToken);
            File.Move(tempPath, path, overwrite: true);
        }

        private static void DeleteStaleChunkFiles(string wwwroot, int keepCount)
        {
            foreach (var file in Directory.EnumerateFiles(wwwroot, "sitemap-*.xml"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (int.TryParse(name["sitemap-".Length..], out var n) && n > keepCount)
                    File.Delete(file);
            }
        }
    }
}
