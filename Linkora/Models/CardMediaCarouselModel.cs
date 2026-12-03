using Linkora.Models;

namespace Linkora.Models
{
    public class CardMediaCarouselModel
    {
        public List<ProductMedia> Media { get; set; } = [];
        public string Alt { get; set; } = "";
        public bool Compact { get; set; } = false;
        public bool ShowDots { get; set; } = true;
        public bool ShowCounter { get; set; } = true;
    }
}
