using Linkora.Repositories;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;

namespace Linkora.Controllers
{
    public class CategoryController(ICategoryRepository categoryRepository, IProductRepository productRepository, IConfiguration configuration) : Controller
    {
        private readonly ICategoryRepository _categoryRepository = categoryRepository;
        private readonly IProductRepository _productRepository = productRepository;
        private readonly IConfiguration _configuration = configuration;

        public async Task<IActionResult> Index(int id, string sort = "new", string? q = null, string? city = null, int page = 1)
        {
            var category = await _categoryRepository.GetByIdAsync(id);
            if (category == null) return NotFound();

            var breadcrumb = await _categoryRepository.GetBreadcrumbAsync(id);
            var children = await _categoryRepository.GetChildrenAsync(id);
            var parameters = await _categoryRepository.GetParametersAsync(breadcrumb.Select(c => c.Id), forFilter: true);
            parameters = parameters.Where(p => p.Param.Type != 7).ToList();

            var filters = new Dictionary<int, List<string>>();
            var rangeFrom = new Dictionary<int, decimal>();
            var rangeTo = new Dictionary<int, decimal>();

            foreach (var key in Request.Query.Keys)
            {
                if (!key.StartsWith("p_")) continue;
                var parts = key.Split('_');
                if (parts.Length == 2 && int.TryParse(parts[1], out int paramId))
                {
                    var vals = Request.Query[key].Where(v => !string.IsNullOrEmpty(v)).ToList();
                    if (vals.Count > 0) filters[paramId] = vals;
                }
                else if (parts.Length == 3 && int.TryParse(parts[1], out int rangeId))
                {
                    var raw = Request.Query[key].FirstOrDefault();
                    if (decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal dval))
                        if (parts[2] == "from") rangeFrom[rangeId] = dval;
                        else if (parts[2] == "to") rangeTo[rangeId] = dval;
                }
            }

            decimal? priceFrom = null, priceTo = null;
            bool priceOnly = false;
            if (category.HasPrice == true)
            {
                priceOnly = Request.Query["price_only"].FirstOrDefault() == "1";
                if (decimal.TryParse(Request.Query["price_from"].FirstOrDefault(), NumberStyles.Number, CultureInfo.InvariantCulture, out var pf) && pf >= 0) priceFrom = pf;
                if (decimal.TryParse(Request.Query["price_to"].FirstOrDefault(), NumberStyles.Number, CultureInfo.InvariantCulture, out var pt) && pt >= 0) priceTo = pt;
            }

            bool shippingOnly = Request.Query["shipping_only"].FirstOrDefault() == "1";

            var priceBounds = await _productRepository.GetPriceBoundsAsync(id, includeDescendants: true);
            var priceMax = Math.Max(100000m, RoundUpPrice(Math.Max(priceBounds.Max, Math.Max(priceFrom ?? 0, priceTo ?? 0))));

            var result = await _productRepository.GetByCategoryAsync(id, includeDescendants: true, sort, filters, rangeFrom, rangeTo, city, q, page, priceFrom, priceTo, priceOnly, shippingOnly);
            await _productRepository.LoadMediaAsync(result.Items);

            ViewBag.City = city;
            ViewBag.Category = category;
            ViewBag.Breadcrumb = breadcrumb;
            ViewBag.Children = children;
            ViewBag.Parameters = parameters;
            ViewBag.Products = result.Items;
            ViewBag.Page = result.CurrentPage;
            ViewBag.TotalPages = result.TotalPages;
            ViewBag.Total = result.Total;
            ViewBag.Sort = sort;
            ViewBag.Search = q;
            ViewBag.HasPriceSort = category.HasPrice;
            ViewBag.PriceFrom = priceFrom;
            ViewBag.PriceTo = priceTo;
            ViewBag.PriceMax = priceMax;
            ViewBag.PriceOnly = priceOnly;
            ViewBag.ShippingOnly = shippingOnly;
            ViewBag.Filters = filters;
            ViewBag.RangeFrom = rangeFrom;
            ViewBag.RangeTo = rangeTo;
            ViewBag.GoogleMapsApiKey = _configuration["GoogleMaps:ApiKey"];
            return View();
        }

        private static decimal RoundUpPrice(decimal value)
        {
            if (value <= 0) return 1000m;
            var magnitude = (decimal)Math.Pow(10, Math.Floor(Math.Log10((double)value)));
            var normalized = value / magnitude;
            var nice = normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10;
            return nice * magnitude;
        }

        [HttpGet]
        public async Task<IActionResult> All() => Json((await _categoryRepository.GetAllAsync()).Select(c => new
        {
            c.Id,
            c.ParentId,
            c.Name,
            nameEn = c.NameEn ?? c.Name,
            nameLv = c.NameLV ?? c.Name,
            nameRu = c.NameRU ?? c.Name
        }));
    }
}