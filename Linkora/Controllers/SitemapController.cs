using Linkora.Services;
using Microsoft.AspNetCore.Mvc;

namespace Linkora.Controllers
{
    public class SitemapController(SitemapService sitemap) : Controller
    {
        private string RequestBaseUrl => $"{Request.Scheme}://{Request.Host}";

        [HttpGet]
        [Route("sitemap.xml")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> Index()
        {
            await sitemap.EnsureGeneratedAsync();
            if (!sitemap.HasUrls) return NotFound();

            var xml = sitemap.UrlCount <= 50_000
                ? sitemap.GetEntriesXml(RequestBaseUrl)
                : sitemap.GetIndexXml(RequestBaseUrl);

            return Xml(xml);
        }

        [HttpGet]
        [Route("sitemap-{number:int}.xml")]
        public async Task<IActionResult> Chunk(int number)
        {
            await sitemap.EnsureGeneratedAsync();

            var xml = sitemap.GetChunkXml(number, RequestBaseUrl);
            return string.IsNullOrEmpty(xml) ? NotFound() : Xml(xml);
        }

        [HttpGet]
        [Route("robots.txt")]
        public async Task<IActionResult> Robots()
        {
            await sitemap.EnsureGeneratedAsync();
            return Content(sitemap.GetRobotsTxt(RequestBaseUrl), "text/plain; charset=utf-8");
        }

        private ContentResult Xml(string xml) => Content(xml, "application/xml; charset=utf-8");
    }
}
