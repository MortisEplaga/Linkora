using Linkora.Repositories;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Linkora.Services
{
    public class SitemapEntry
    {
        public string Path { get; init; } = "";
        public DateTime? LastMod { get; init; }
        public string ChangeFreq { get; init; } = "weekly";
        public double Priority { get; init; }
    }

    public class SitemapService : BackgroundService
    {
        private static readonly XNamespace SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";
        private const int MaxUrlsPerFile = 50_000;

        private readonly ILogger<SitemapService> _logger;
        private readonly IServiceScopeFactory _serviceScopeFactory;
        private readonly IWebHostEnvironment _environment;
        private readonly IConfiguration _configuration;
        private readonly SemaphoreSlim _generationLock = new(1, 1);
        private readonly TimeSpan _interval = TimeSpan.FromHours(6);

        private volatile List<SitemapEntry> _entries = new();
        private volatile string? _publicBaseUrl;

        public SitemapService(ILogger<SitemapService> logger, IServiceScopeFactory serviceScopeFactory, IWebHostEnvironment environment, IConfiguration configuration)
        {
            _logger = logger;
            _serviceScopeFactory = serviceScopeFactory;
            _environment = environment;
            _configuration = configuration;
        }

        public bool HasUrls => _entries.Count > 0;

        public int UrlCount => _entries.Count;

        public async Task EnsureGeneratedAsync()
        {
            if (_entries.Count > 0) return;

            await _generationLock.WaitAsync();
            try
            {
                if (_entries.Count == 0) await GenerateAsync();
            }
            finally
            {
                _generationLock.Release();
            }
        }

        public string GetEntriesXml(string? fallbackBaseUrl = null)
        {
            var entries = _entries;
            return Serialize(BuildUrlSet(entries, ResolveBaseUrl(fallbackBaseUrl)));
        }

        public string GetChunkXml(int chunkNumber, string? fallbackBaseUrl = null)
        {
            var chunks = _entries.Chunk(MaxUrlsPerFile).ToList();
            if (chunkNumber < 1 || chunkNumber > chunks.Count) return "";

            return Serialize(BuildUrlSet(chunks[chunkNumber - 1], ResolveBaseUrl(fallbackBaseUrl)));
        }

        public string GetIndexXml(string? fallbackBaseUrl = null)
        {
            var baseUrl = ResolveBaseUrl(fallbackBaseUrl);
            var chunks = (int)Math.Ceiling(_entries.Count / (double)MaxUrlsPerFile);

            var index = new XDocument(
                new XDeclaration("1.0", "UTF-8", null),
                new XElement(SitemapNs + "sitemapindex",
                    Enumerable.Range(1, chunks).Select(i => new XElement(SitemapNs + "sitemap",
                        new XElement(SitemapNs + "loc", $"{baseUrl}/sitemap-{i}.xml"),
                        new XElement(SitemapNs + "lastmod", DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))));

            return Serialize(index);
        }

        public string GetRobotsTxt(string? fallbackBaseUrl = null)
        {
            var baseUrl = ResolveBaseUrl(fallbackBaseUrl);
            var sitemapUrl = string.IsNullOrWhiteSpace(baseUrl) ? "/sitemap.xml" : $"{baseUrl}/sitemap.xml";

            return $"""
                User-agent: *
                Disallow: /Admin/
                Disallow: /Account/
                Disallow: /Api/
                Disallow: /Product/My
                Disallow: /Product/Create
                Disallow: /Product/Edit
                Disallow: /r/

                Sitemap: {sitemapUrl}
                """;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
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

        private string? ResolveBaseUrl(string? fallbackBaseUrl)
        {
            var configured = _publicBaseUrl;
            if (!string.IsNullOrWhiteSpace(configured)) return configured;
            return string.IsNullOrWhiteSpace(fallbackBaseUrl) ? null : fallbackBaseUrl.TrimEnd('/');
        }

        private async Task GenerateAsync(CancellationToken stoppingToken = default)
        {
            var configured = _configuration["PublicBaseUrl"]?.TrimEnd('/');

            using var scope = _serviceScopeFactory.CreateScope();
            var productRepository = scope.ServiceProvider.GetRequiredService<IProductRepository>();
            var categoryRepository = scope.ServiceProvider.GetRequiredService<ICategoryRepository>();
            var sellerRepository = scope.ServiceProvider.GetRequiredService<ISellerRepository>();

            if (!string.IsNullOrWhiteSpace(configured) && !configured.Contains("localhost", StringComparison.OrdinalIgnoreCase))
            {
                _publicBaseUrl = configured;
            }
            else
            {
                _publicBaseUrl = null;
                _logger.LogWarning(
                    "PublicBaseUrl is not set to a public domain (got '{Value}'). Sitemap URLs are resolved from the incoming request.",
                    configured ?? "null");
            }

            var entries = new List<SitemapEntry>
            {
                new() { Path = "/", ChangeFreq = "daily", Priority = 1.0 },
                new() { Path = "/terms", ChangeFreq = "monthly", Priority = 0.3 }
            };

            foreach (var category in await categoryRepository.GetAllAsync())
                entries.Add(new SitemapEntry { Path = $"/Category/Index/{category.Id}", ChangeFreq = "daily", Priority = 0.8 });

            foreach (var (id, createdAt) in await productRepository.GetActiveForSitemapAsync())
                entries.Add(new SitemapEntry { Path = $"/Product/Details/{id}", LastMod = createdAt, ChangeFreq = "weekly", Priority = 0.7 });

            foreach (var sellerId in await sellerRepository.GetActiveSellerIdsAsync())
                entries.Add(new SitemapEntry { Path = $"/Seller/Index/{sellerId}", ChangeFreq = "weekly", Priority = 0.6 });

            stoppingToken.ThrowIfCancellationRequested();
            _entries = entries;

            _logger.LogInformation("Sitemap refreshed: {Count} URLs, base '{Base}'", entries.Count, _publicBaseUrl ?? "<from request>");

            TryWriteFiles(entries);
        }

        private void TryWriteFiles(List<SitemapEntry> entries)
        {
            var webRoot = _environment.WebRootPath;
            if (string.IsNullOrWhiteSpace(webRoot)) return;

            try
            {
                Directory.CreateDirectory(webRoot);
                var baseUrl = _publicBaseUrl ?? "";

                if (entries.Count <= MaxUrlsPerFile)
                {
                    WriteAtomically(Path.Combine(webRoot, "sitemap.xml"), Serialize(BuildUrlSet(entries, baseUrl)));
                    DeleteStaleChunkFiles(webRoot, keepCount: 0);
                }
                else
                {
                    var chunks = entries.Chunk(MaxUrlsPerFile).ToList();
                    for (var i = 0; i < chunks.Count; i++)
                        WriteAtomically(Path.Combine(webRoot, $"sitemap-{i + 1}.xml"), Serialize(BuildUrlSet(chunks[i], baseUrl)));

                    var index = new XDocument(
                        new XDeclaration("1.0", "UTF-8", null),
                        new XElement(SitemapNs + "sitemapindex",
                            Enumerable.Range(1, chunks.Count).Select(i => new XElement(SitemapNs + "sitemap",
                                new XElement(SitemapNs + "loc", $"{baseUrl}/sitemap-{i}.xml")))));

                    WriteAtomically(Path.Combine(webRoot, "sitemap.xml"), Serialize(index));
                    DeleteStaleChunkFiles(webRoot, keepCount: chunks.Count);
                }

                WriteAtomically(Path.Combine(webRoot, "robots.txt"), GetRobotsTxt());
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not write sitemap files to '{WebRoot}'. They are still served from memory at /sitemap.xml",
                    webRoot);
            }
        }

        private static XDocument BuildUrlSet(IEnumerable<SitemapEntry> entries, string? baseUrl)
        {
            var prefix = string.IsNullOrWhiteSpace(baseUrl) ? "" : baseUrl.TrimEnd('/');

            var elements = entries.Select(e =>
            {
                var element = new XElement(SitemapNs + "url",
                    new XElement(SitemapNs + "loc", prefix + e.Path));
                if (e.LastMod.HasValue)
                    element.Add(new XElement(SitemapNs + "lastmod", e.LastMod.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
                element.Add(new XElement(SitemapNs + "changefreq", e.ChangeFreq));
                element.Add(new XElement(SitemapNs + "priority", e.Priority.ToString("0.0", CultureInfo.InvariantCulture)));
                return element;
            });

            return new XDocument(
                new XDeclaration("1.0", "UTF-8", null),
                new XElement(SitemapNs + "urlset", elements));
        }

        private static string Serialize(XDocument document)
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            document.Save(writer, SaveOptions.None);
            return writer.ToString();
        }

        private static void WriteAtomically(string path, string content)
        {
            var tempPath = path + ".tmp";
            File.WriteAllText(tempPath, content, new UTF8Encoding(false));
            File.Move(tempPath, path, overwrite: true);
        }

        private static void DeleteStaleChunkFiles(string webroot, int keepCount)
        {
            foreach (var file in Directory.EnumerateFiles(webroot, "sitemap-*.xml"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (int.TryParse(name["sitemap-".Length..], out var n) && n > keepCount)
                    File.Delete(file);
            }
        }
    }
}
