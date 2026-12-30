using Linkora.Models;

namespace Linkora.Repositories
{
    public interface IProductRepository
    {
        Task<Product?> GetByIdAsync(int id);
        Task<List<Product>> GetSimilarAsync(int categoryId, int excludeId, int count = 8);
        Task<List<Product>> GetByUserAsync(int userId, string status = "active");
        Task UpdateAsync(Product product, Dictionary<int, string> paramValues);
        Task<Dictionary<int, string>> GetParamValuesAsync(int productId);
        Task<Dictionary<string, int>> GetCountsByStatusAsync(int userId);
        Task<(decimal Min, decimal Max)> GetPriceBoundsAsync(int rootCategoryId, bool includeDescendants = true);
        Task<PagedResult<Product>> GetByCategoryAsync(int rootCategoryId, bool includeDescendants = true, string sort = "new", Dictionary<int, List<string>>? filters = null, 
                                               Dictionary<int, decimal>? rangeFrom = null, Dictionary<int, decimal>? rangeTo = null, string? city = null, string? search = null, int page = 1, decimal? priceFrom = null, decimal? priceTo = null, bool priceOnly = false, bool shippingOnly = false); 
        Task<bool> CompleteDealAsync(int productId, int sellerId, int buyerId, bool includeArchived = false, bool? withDelivery = null);
        Task<bool> ReactivateProductAsync(int productId, int userId);
        Task ArchiveProductsByUserAsync(int userId);
        Task<IEnumerable<Product>> GetUserProductsByStatusAsync(int userId, string status);
        Task<bool> UpdateProductStatusAsync(int productId, ProductStatus status);
        Task<int> CreateAsync(Product product, Dictionary<int, string> paramValues, int publishDurationDays = 30);
        Task<List<int>> CreateImportedListingsAsync(int userId, List<ImportListing> listings, string lang = "lv");
        Task<List<ExportListing>> GetListingsForExportAsync(int userId, int categoryId, string lang);
        Task<List<ProductMedia>> GetMediaAsync(int productId);
        Task LoadMediaAsync(IEnumerable<Product> products);
        Task SaveMediaAsync(int productId, List<ProductMedia> media);
        Task DeleteMediaAsync(int productId);
        Task IncrementViewCountAsync(int productId);
        Task DeleteAsync(int productId);
        Task<Dictionary<int, string>> GetParamDisplayValuesAsync(int productId, string lang);
        Task<CategoryRulesDto> GetCategoryRulesAsync(IEnumerable<int> categoryIds);
        Task<(List<AdminConfOptionRow> Items, int TotalCount)> GetUnconfirmedOptionsAsync();
        Task<bool> ApproveSelectOptionAsync(int optionId);
        Task<bool> RejectProductAndOptionAsync(int optionId, int productId);
        Task<int> RecalculateModerationScoreAsync(int productId);
        Task<List<int>> GetFavouriteSubscriberIdsAsync(int productId, int excludeUserId);
        Task<List<Product>> GetPurchasedByUserAsync(int userId);
        Task<int> GetPurchasedConversationCountAsync(int userId);
        Task DeleteSpecificMediaAsync(IEnumerable<int> mediaIds);
        Task UpdatePublishDurationAsync(int productId, int userId, int days);
        Task<List<int>> GetSubscriberIdsExcludingAsync(int sellerId, int excludeBuyerId);
        Task<int> ArchiveExpiredProductsAsync();
        Task<int> ProcessMediaDeletionQueueAsync();
        Task<bool> HasActiveShipmentAsync(int productId);
        Task<List<(int Id, int UserId, string Name)>> GetProductsExpiringSoonAsync();
        Task<List<(int Id, DateTime? CreatedAt)>> GetActiveForSitemapAsync();
        Task<int> RewriteImagePathAsync(string oldPath, string newPath);
    }
}