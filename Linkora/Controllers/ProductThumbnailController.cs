using Linkora.Services;
using Microsoft.AspNetCore.Mvc;

namespace Linkora.Controllers;

public class ProductThumbnailController : Controller
{
    [HttpGet("/product-thumbnail/{name}")]
    public async Task<IActionResult> Get(string name, int? w, CancellationToken ct)
    {
        var original = "/img/products/" + name;
        if (ProductThumbnails.Url(original) == original) return NotFound();

        var width = w ?? 480;
        if (width <= 0) return BadRequest();

        var thumbnail = ProductThumbnails.ExistingPath(name, width);
        if (thumbnail == null)
        {
            // Do not serve a stale 1x1 file (or redirect to it) when an older
            // deployment left an invalid variant behind. Generate just the
            // requested size and validate it before returning it.
            await ProductThumbnails.GenerateAsync(name, width, ct);
            thumbnail = ProductThumbnails.ExistingPath(name, width);
        }

        Response.Headers.CacheControl = "public,max-age=0,must-revalidate";
        if (thumbnail == null)
        {
            if (!System.IO.File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "img", "products", name))) return NotFound();
            return Redirect(original);
        }
        return PhysicalFile(thumbnail, "image/webp", enableRangeProcessing: false);
    }
}
