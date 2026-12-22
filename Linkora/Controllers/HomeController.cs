using Linkora.Repositories;
using Microsoft.AspNetCore.Mvc;

namespace Linkora.Controllers
{
    public class HomeController(ICategoryRepository categoryRepository, IConfiguration configuration) : Controller
    {
        private const int RootCategoryId = 3711;

        private readonly ICategoryRepository _categoryRepository = categoryRepository;
        private readonly IConfiguration _configuration = configuration;

        public async Task<IActionResult> Index()
        {
            var baseUrl = _configuration["PublicBaseUrl"];
            if (string.IsNullOrWhiteSpace(baseUrl) || baseUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase))
                baseUrl = $"{Request.Scheme}://{Request.Host}";
            ViewData["CanonicalUrl"] = $"{baseUrl.TrimEnd('/')}/";

            return View(await _categoryRepository.GetChildrenAsync(RootCategoryId));
        }
        public IActionResult Terms()
        {
            return View();
        }
    }
}