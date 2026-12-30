using Linkora.Services;
using Linkora.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using System.Text.RegularExpressions;

namespace Linkora.Repositories
{
    public class ProductRepository(IConfiguration configuration, ILogger<ProductRepository> logger, IMemoryCache cache, ISelectOptionRepository selectOptions, IPointsLedgerRepository pointsLedger) : SqlRepositoryBase(configuration), IProductRepository
    {
        private readonly ILogger<ProductRepository> _logger = logger;
        private readonly IMemoryCache _cache = cache;
        private readonly ISelectOptionRepository _selectOptions = selectOptions;
        private readonly IPointsLedgerRepository _pointsLedger = pointsLedger;
        private const string EffectiveBoostExpr = @"(SELECT MAX(v) FROM (VALUES
            (CASE WHEN p.PaidBoostLevel IS NOT NULL AND p.PaidBoostExpiresAt > SYSUTCDATETIME() THEN p.PaidBoostLevel END),
            (CASE WHEN p.SubscriptionBoostLevel IS NOT NULL AND p.SubscriptionBoostExpiresAt > SYSUTCDATETIME() THEN p.SubscriptionBoostLevel END)) AS t(v))";

        public async Task<CategoryRulesDto> GetCategoryRulesAsync(IEnumerable<int> categoryIds)
        {
            var idList = categoryIds.ToList();
            if (idList.Count == 0) return new CategoryRulesDto();
            var (inClause, inParams) = BuildInClause(idList, "@cid");
            var result = new CategoryRulesDto();
            await using var conn = await OpenConnectionAsync();
            await using var cmd = new SqlCommand($@"SELECT TargetParamId,TriggerParamId,TriggerValue,TriggerOperator,Action FROM ParameterVisibilityRules WHERE CategoryId IN ({inClause});SELECT ParamId,RuleType,RuleValue,TriggerParamId,TriggerValue,ErrorMessageKey FROM ParameterValidationRules WHERE ParamId IN (SELECT Id FROM Parameters WHERE CategoryId IN ({inClause}));SELECT ScriptPath FROM ParameterCustomScripts WHERE CategoryId IN ({inClause});", conn);
            foreach (var prm in inParams) cmd.Parameters.Add(prm);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.VisibilityRules.Add(new VisibilityRuleDto { TargetParamId = reader.GetInt32(0), TriggerParamId = reader.GetInt32(1), TriggerValue = reader.GetStringOrNull(2), TriggerOperator = reader.GetString(3), Action = reader.GetString(4) });
            await reader.NextResultAsync();
            while (await reader.ReadAsync()) result.ValidationRules.Add(new ValidationRuleDto { ParamId = reader.GetInt32(0), RuleType = reader.GetString(1), RuleValue = reader.GetStringOrNull(2), TriggerParamId = reader.GetInt32OrNull(3), TriggerValue = reader.GetStringOrNull(4), ErrorMessageKey = reader.GetStringOrNull(5) });
            await reader.NextResultAsync();
            while (await reader.ReadAsync()) result.CustomScriptPaths.Add(reader.GetString(0));
            return result;
        }
        public async Task<PagedResult<Product>> GetByCategoryAsync(int rootCategoryId, bool includeDescendants = true, string sort = "new",
            Dictionary<int, List<string>>? filters = null, Dictionary<int, decimal>? rangeFrom = null, Dictionary<int, decimal>? rangeTo = null,
            string? city = null, string? search = null, int page = 1, decimal? priceFrom = null, decimal? priceTo = null, bool priceOnly = false, bool shippingOnly = false)
        {
            if (page < 1) page = 1;
            const int pageSize = 20;
            int skip = (page - 1) * pageSize;

            var promoCount = await GetPromoCountCachedAsync(rootCategoryId, includeDescendants, shippingOnly);
            var (_, topCount) = await QueryProductsAsync(rootCategoryId, includeDescendants, sort,
                            $"{EffectiveBoostExpr} = {(short)PromotionTier.Top}", filters, rangeFrom, rangeTo, city, search, offset: null, limit: 0, priceFrom: priceFrom, priceTo: priceTo, priceOnly: priceOnly, shippingOnly: shippingOnly);
            var promoTake = Math.Max(0, Math.Min(pageSize, promoCount - skip));
            var promoSkip = Math.Min(skip, promoCount);
            var afterPromo = Math.Max(0, skip - promoCount);

            var topTake = Math.Max(0, Math.Min(pageSize - promoTake, topCount - afterPromo));
            var topSkip = Math.Min(afterPromo, topCount);
            var afterTop = Math.Max(0, afterPromo - topCount);

            var filteredSkip = afterTop;
            var filteredTake = Math.Max(0, pageSize - promoTake - topTake);

            var promoTask = promoTake > 0
                ? QueryProductsAsync(rootCategoryId, includeDescendants, sort,
                    $"{EffectiveBoostExpr} = {(short)PromotionTier.Vip}",
                    null, null, null, null, null, promoSkip, promoTake, shippingOnly: shippingOnly)
                : Task.FromResult((new List<Product>(), promoCount));

            var topTask = topTake > 0
                ? QueryProductsAsync(rootCategoryId, includeDescendants, sort,
                    $"{EffectiveBoostExpr} = {(short)PromotionTier.Top}",
                    filters, rangeFrom, rangeTo, city, search, topSkip, topTake, priceFrom, priceTo, priceOnly, shippingOnly)
                : Task.FromResult((new List<Product>(), topCount));

            var filteredTask = QueryProductsAsync(rootCategoryId, includeDescendants, sort,
                $"({EffectiveBoostExpr} IS NULL OR {EffectiveBoostExpr} < {(short)PromotionTier.Top})",
                filters, rangeFrom, rangeTo, city, search,
                offset: filteredSkip, limit: filteredTake, priceFrom: priceFrom, priceTo: priceTo, priceOnly: priceOnly, shippingOnly: shippingOnly);

            var (promoItems, _) = await promoTask;
            var (topItems, _) = await topTask;
            var (filteredItems, filteredTotal) = await filteredTask;

            var total = promoCount + topCount + filteredTotal;

            return new PagedResult<Product>
            {
                Items = promoItems.Concat(topItems).Concat(filteredItems).ToList(),
                CurrentPage = page,
                TotalPages = (int)Math.Ceiling(total / (double)pageSize),
                Total = total
            };
        }
        public async Task<(decimal Min, decimal Max)> GetPriceBoundsAsync(int rootCategoryId, bool includeDescendants = true)
        {
            var cacheKey = $"price_bounds_{rootCategoryId}_{includeDescendants}";
            if (_cache.TryGetValue(cacheKey, out (decimal Min, decimal Max) cached)) return cached;

            var catCondition = includeDescendants
                ? "INNER JOIN CategoryClosure cc ON cc.DescendantId = p.CategoryId AND cc.AncestorId = @RootCategoryId"
                : "WHERE p.CategoryId = @RootCategoryId";
            var whereKeyword = includeDescendants ? "WHERE" : "AND";

            var sql = $@"SELECT MIN(p.Price), MAX(p.Price) FROM Products p {catCondition} {whereKeyword} (p.Status = 'active' OR p.Status IS NULL) AND p.Price IS NOT NULL";
            var rows = await QueryAsync(sql,
                r => (Min: r.IsDBNull(0) ? 0m : Math.Floor(r.GetDecimal(0)),
                      Max: r.IsDBNull(1) ? 0m : Math.Ceiling(r.GetDecimal(1))),
                p => p.AddWithValue("@RootCategoryId", rootCategoryId));

            var bounds = rows.FirstOrDefault();
            if (bounds == default) bounds = (0m, 1000m);
            if (bounds.Max <= bounds.Min) bounds = (bounds.Min, bounds.Min + 1000m);
            _cache.Set(cacheKey, bounds, TimeSpan.FromSeconds(45));
            return bounds;
        }

        private async Task<int> GetPromoCountCachedAsync(int rootCategoryId, bool includeDescendants, bool shippingOnly = false)
        {
            var cacheKey = $"promo_count_{rootCategoryId}_{includeDescendants}_{shippingOnly}";

            if (_cache.TryGetValue(cacheKey, out int cached)) return cached;

            var catCondition = includeDescendants
                ? "INNER JOIN CategoryClosure cc ON cc.DescendantId = p.CategoryId AND cc.AncestorId = @RootCategoryId"
                : "WHERE p.CategoryId = @RootCategoryId";
            var whereKeyword = includeDescendants ? "WHERE" : "AND";

            var countQuery = $@"SELECT COUNT(*) FROM Products p {catCondition} {whereKeyword} (p.Status = 'active' OR p.Status IS NULL) AND {EffectiveBoostExpr} >= {(short)PromotionTier.Top}{(shippingOnly ? " AND p.ShippingEnabled = 1" : "")}"; 
            var count = (await QueryAsync(countQuery, r => r.GetInt32(0), p => p.AddWithValue("@RootCategoryId", rootCategoryId))).FirstOrDefault();

            _cache.Set(cacheKey, count, TimeSpan.FromSeconds(45));
            return count;
        }
        private async Task<(List<Product> Items, int Total)> QueryProductsAsync(int rootCategoryId, bool includeDescendants, string sort, string promotionClause, Dictionary<int, List<string>>? filters,
                                                                                Dictionary<int, decimal>? rangeFrom, Dictionary<int, decimal>? rangeTo, string? city, string? search, int? offset, int? limit, decimal? priceFrom = null, decimal? priceTo = null, bool priceOnly = false, bool shippingOnly = false)
        {
            var whereClauses = new List<string> { promotionClause };
            var commonParams = new List<SqlParameter>();
            int pIdx = 0;

            if (filters != null)
                foreach (var (paramId, values) in filters)
                {
                    if (values is null || values.Count == 0) continue;
                    var fvNames = values.Select((_, i) => $"@fv{pIdx}_{i}").ToList();
                    whereClauses.Add($@"EXISTS (SELECT 1 FROM MapperProductParam m 
                        WHERE m.ProductId = p.Id AND m.ParamId = @fp{pIdx} 
                        AND m.Value IN ({string.Join(",", fvNames)}))");
                    commonParams.Add(new SqlParameter($"@fp{pIdx}", paramId));
                    for (int i = 0; i < values.Count; i++)
                        commonParams.Add(new SqlParameter($"@fv{pIdx}_{i}", values[i]));
                    pIdx++;
                }

            if (rangeFrom != null || rangeTo != null)
            {
                var rangeIds = new HashSet<int>();
                if (rangeFrom != null) foreach (var k in rangeFrom.Keys) rangeIds.Add(k);
                if (rangeTo != null) foreach (var k in rangeTo.Keys) rangeIds.Add(k);

                foreach (var paramId in rangeIds)
                {
                    var conditions = new List<string>();
                    commonParams.Add(new SqlParameter($"@rp{pIdx}", paramId));
                    if (rangeFrom != null && rangeFrom.TryGetValue(paramId, out var from))
                    {
                        conditions.Add($"TRY_CAST(m.Value AS decimal(18,2)) >= @rf{pIdx}");
                        commonParams.Add(new SqlParameter($"@rf{pIdx}", from));
                    }
                    if (rangeTo != null && rangeTo.TryGetValue(paramId, out var to))
                    {
                        conditions.Add($"TRY_CAST(m.Value AS decimal(18,2)) <= @rt{pIdx}");
                        commonParams.Add(new SqlParameter($"@rt{pIdx}", to));
                    }
                    whereClauses.Add($@"EXISTS (SELECT 1 FROM MapperProductParam m 
                        WHERE m.ProductId = p.Id AND m.ParamId = @rp{pIdx} 
                        AND {string.Join(" AND ", conditions)})");
                    pIdx++;
                }
            }

            if (!string.IsNullOrEmpty(city))
            {

                var cityName = city.Trim();
                whereClauses.Add("(p.Address = @City OR p.Address LIKE @CityPrefix ESCAPE '\\')");
                commonParams.Add(new SqlParameter("@City", cityName));
                commonParams.Add(new SqlParameter("@CityPrefix", EscapeLike(cityName) + ",%"));
            }
            var priceConds = new List<string>();
            if (priceFrom.HasValue)
            {
                priceConds.Add("p.Price >= @PriceFrom");
                commonParams.Add(new SqlParameter("@PriceFrom", priceFrom.Value));
            }
            if (priceTo.HasValue)
            {
                priceConds.Add("p.Price <= @PriceTo");
                commonParams.Add(new SqlParameter("@PriceTo", priceTo.Value));
            }

            if (priceOnly) whereClauses.Add("p.Price IS NOT NULL" + (priceConds.Count > 0 ? " AND " + string.Join(" AND ", priceConds) : ""));
            else if (priceConds.Count > 0) whereClauses.Add($"(p.Price IS NULL OR ({string.Join(" AND ", priceConds)}))");

            if (shippingOnly) whereClauses.Add("p.ShippingEnabled = 1");

            if (!string.IsNullOrEmpty(search))
            {
                var fullTextQuery = string.Join(" AND ", search
                    .Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => t.Trim('"', '*'))
                    .Where(t => t.Length > 0)
                    .Select(t => Regex.Replace(t, @"[^\p{L}\p{N}_\-]", ""))
                    .Where(t => t.Length > 0)
                    .Select(t => $"\"{t}*\""));
                if (fullTextQuery.Length > 0)
                {
                    whereClauses.Add("CONTAINS((p.Name, p.Description), @SearchTerm)");
                    commonParams.Add(new SqlParameter("@SearchTerm", fullTextQuery));
                }
            }

            var catCondition = includeDescendants
                ? "INNER JOIN CategoryClosure cc ON cc.DescendantId = p.CategoryId AND cc.AncestorId = @RootCategoryId"
                : "WHERE p.CategoryId = @RootCategoryId";
            var whereKeyword = includeDescendants ? "WHERE" : "AND";
            var fullWhere = $"{whereKeyword} (p.Status = 'active' OR p.Status IS NULL) AND ({string.Join(" AND ", whereClauses)})";

            var countQuery = $@"SELECT COUNT(*) FROM Products p LEFT JOIN Users u ON u.Id = p.UserId {catCondition} {fullWhere}";
            var countParams = new List<SqlParameter> { new SqlParameter("@RootCategoryId", rootCategoryId) };
            countParams.AddRange(commonParams.Select(p => new SqlParameter(p.ParameterName, p.Value)));
            var total = (await QueryAsync(countQuery, r => r.GetInt32(0), p => { foreach (var sp in countParams) p.Add(sp); })).FirstOrDefault();

            if (limit is 0) return (new List<Product>(), total);

            var baseOrder = sort switch
            {
                "cheap" => "CASE WHEN p.Price IS NULL THEN 1 ELSE 0 END, p.Price ASC",
                "expensive" => "CASE WHEN p.Price IS NULL THEN 1 ELSE 0 END, p.Price DESC",
                _ => "p.CreatedAt DESC"
            };
            var pagingClause = limit.HasValue ? $"OFFSET {offset ?? 0} ROWS FETCH NEXT {limit.Value} ROWS ONLY" : "";

            var dataQuery = $@"SELECT p.Id, p.Name, p.Description, p.Address, p.CreatedAt, 
                       COALESCE((SELECT TOP 1 pm.FilePath FROM ProductMedia pm WHERE pm.ProductId = p.Id ORDER BY pm.SortOrder), p.AvatarUrl) AS AvatarUrl,
                       u.UserName, u.AvatarUrl, u.IsCompany, u.Phone, u.Email, u.CreatedAt, u.Id,
                       u.TelegramUrl, u.WhatsAppUrl, u.WebsiteUrl, p.Price, p.Lat, p.Lng,
                       p.SubscriptionBoostLevel, p.SubscriptionBoostExpiresAt, p.PaidBoostLevel, p.PaidBoostExpiresAt
                       FROM Products p LEFT JOIN Users u ON u.Id = p.UserId
                       {catCondition} {fullWhere}
                       ORDER BY {baseOrder}, p.Id
                       {pagingClause}";

            var dataParams = new List<SqlParameter> { new SqlParameter("@RootCategoryId", rootCategoryId) };
            dataParams.AddRange(commonParams.Select(p => new SqlParameter(p.ParameterName, p.Value)));

            var items = await QueryAsync(dataQuery, r => MapProductRow(r), p => { foreach (var sp in dataParams) p.Add(sp); });

            return (items, total);
        }

        private static string EscapeLike(string value) =>
            value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");

        private static Product MapProductRow(SqlDataReader r) => new()
        {
            Id = r.GetInt32(0),
            Name = r.GetStringOrDefault(1),
            Description = r.GetStringOrNull(2),
            Address = r.GetStringOrNull(3),
            CreatedAt = r.GetDateTimeOrNull(4),
            AvatarUrl = r.GetStringOrNull(5),
            Seller = new UserSummary
            {
                Id = r.GetInt32OrDefault(12),
                UserName = r.GetStringOrNull(6),
                AvatarUrl = r.GetStringOrNull(7),
                IsCompany = r.GetBooleanOrDefault(8),
                Phone = r.GetStringOrNull(9),
                Email = r.GetStringOrNull(10),
                CreatedAt = r.GetDateTimeOrNull(11),
                TelegramUrl = r.GetStringOrNull(13),
                WhatsAppUrl = r.GetStringOrNull(14),
                WebsiteUrl = r.GetStringOrNull(15)
            },
            Price = r.GetDecimalOrNull(16),
            Lat = r.GetDecimalOrNull(17),
            Lng = r.GetDecimalOrNull(18),
            SubscriptionBoostLevel = (PromotionTier?)r.GetInt16OrNull(19),
            SubscriptionBoostExpiresAt = r.GetDateTimeOrNull(20),
            PaidBoostLevel = (PromotionTier?)r.GetInt16OrNull(21),
            PaidBoostExpiresAt = r.GetDateTimeOrNull(22)
        };
        public async Task<Dictionary<int, string>> GetParamDisplayValuesAsync(int productId, string lang)
        {
            var rawValues = await QueryAsync(
                @"SELECT m.ParamId, m.Value, p.Type FROM MapperProductParam m
                  JOIN Parameters p ON p.Id = m.ParamId WHERE m.ProductId = @ProductId",
                r => (ParamId: r.GetInt32(0), Value: r.GetStringOrDefault(1), Type: r.GetInt32OrNull(2)),
                p => p.AddWithValue("@ProductId", productId));

            var selectParamIds = rawValues.Where(x => x.Type == 2 || x.Type == 4 || x.Type == 8).Select(x => x.ParamId).Distinct().ToList(); 
            var colorParamIds = rawValues.Where(x => x.Type == 6).Select(x => x.ParamId).Distinct().ToList();

            var options = selectParamIds.Count > 0
                ? await LoadSelectOptionsDictionaryAsync(selectParamIds)
                : new Dictionary<int, (string Value, string ValueLV, string ValueRU)>();
            var colors = colorParamIds.Count > 0
                ? await LoadColorOptionsDictionaryAsync(colorParamIds)
                : new Dictionary<int, (string Name, string NameLV, string NameRU, string Hex)>();

            var result = new Dictionary<int, string>();
            var multiValues = new Dictionary<int, List<string>>();
            foreach (var (paramId, rawValue, type) in rawValues)
            {
                string text;
                if (type == 2 || type == 8) text = ResolveOptionTextFromDictionary(rawValue, options, lang);
                else if (type == 4)
                {
                    var ids = rawValue.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                    var texts = ids.Select(id => ResolveOptionTextFromDictionary(id, options, lang));
                    if (!multiValues.ContainsKey(paramId)) multiValues[paramId] = [];
                    multiValues[paramId].AddRange(texts);
                    continue;
                }
                else if (type == 6) text = int.TryParse(rawValue, out int colorId) && colors.TryGetValue(colorId, out var c) ? Resolve(lang, c.Name, c.NameLV, c.NameRU) : rawValue;
                else text = rawValue;
                result[paramId] = text;
            }
            foreach (var (paramId, list) in multiValues) result[paramId] = string.Join(", ", list);
            return result;
        }
        private string ResolveOptionTextFromDictionary(string idStr, Dictionary<int, (string Value, string ValueLV, string ValueRU)> options, string lang)
        {
            if (!int.TryParse(idStr, out int id) || !options.TryGetValue(id, out var texts)) return idStr;
            return Resolve(lang, texts.Value, texts.ValueLV, texts.ValueRU);
        }
        private async Task<Dictionary<int, (string Value, string ValueLV, string ValueRU)>> LoadSelectOptionsDictionaryAsync(List<int> paramIds)
        {
            var (inClause, parameters) = BuildInClause(paramIds, "@pid");
            var data = await QueryAsync(
                $"SELECT Id,Value,ValueLV,ValueRU FROM SelectOptions WHERE ParamId IN ({inClause})",
                r => (Id: r.GetInt32(0), Value: r.GetString(1), ValueLV: r.GetStringOrDefault(2, r.GetString(1)), ValueRU: r.GetStringOrDefault(3, r.GetString(1))),
                p => { foreach (var prm in parameters) p.Add(prm); });
            return data.ToDictionary(x => x.Id, x => (x.Value, x.ValueLV, x.ValueRU));
        }
        private async Task<Dictionary<int, (string Name, string NameLV, string NameRU, string Hex)>> LoadColorOptionsDictionaryAsync(List<int> paramIds)
        {
            var (inClause, parameters) = BuildInClause(paramIds, "@pid");
            var data = await QueryAsync(
                $"SELECT Id,Name,NameLV,NameRU,HexValue FROM ColorOptions WHERE ParamId IN ({inClause})",
                r => (Id: r.GetInt32(0), Name: r.GetString(1), NameLV: r.GetStringOrDefault(2, r.GetString(1)), NameRU: r.GetStringOrDefault(3, r.GetString(1)), Hex: r.GetString(4)),
                p => { foreach (var prm in parameters) p.Add(prm); });
            return data.ToDictionary(x => x.Id, x => (x.Name, x.NameLV, x.NameRU, x.Hex));
        }
        public async Task<Product?> GetByIdAsync(int id)
        {
            var product = await QuerySingleAsync(@"SELECT p.Id,p.Name,p.Description,p.Address,p.CreatedAt,
                                                           COALESCE((SELECT TOP 1 pm.FilePath FROM ProductMedia pm WHERE pm.ProductId = p.Id ORDER BY pm.SortOrder),p.AvatarUrl) AS AvatarUrl,
                                                           p.CategoryId,p.Status,p.Qty,u.UserName,u.AvatarUrl,u.IsCompany,u.Phone,u.Id,p.UserId,u.Email,u.CreatedAt,
                                                           u.TelegramUrl,u.WhatsAppUrl,u.WebsiteUrl,p.Lat,p.Lng,p.Price,
                                                           p.SubscriptionBoostLevel,p.SubscriptionBoostExpiresAt,p.PaidBoostLevel,p.PaidBoostExpiresAt,
                                                           p.ShippingEnabled,p.ParcelSize,p.WeightKg
                                                    FROM Products p
                                                    LEFT JOIN Users u ON u.Id = p.UserId
                                                    WHERE p.Id = @Id",
                r => new Product
                {
                    Id = r.GetInt32(0),
                    Name = r.GetStringOrDefault(1),
                    Description = r.GetStringOrNull(2),
                    Address = r.GetStringOrNull(3),
                    CreatedAt = r.GetDateTimeOrNull(4),
                    AvatarUrl = r.GetStringOrNull(5),
                    CategoryId = r.GetInt32OrNull(6),
                    Status = r.IsDBNull(7) ? ProductStatus.Active : Enum.Parse<ProductStatus>(r.GetString(7), true),
                    Qty = r.GetInt32OrNull(8),
                    UserId = r.GetInt32OrNull(14),
                    Seller = new UserSummary
                    {
                        Id = r.GetInt32OrDefault(13),
                        UserName = r.GetStringOrNull(9),
                        AvatarUrl = r.GetStringOrNull(10),
                        IsCompany = r.GetBooleanOrDefault(11),
                        Phone = r.GetStringOrNull(12),
                        Email = r.GetStringOrNull(15),
                        CreatedAt = r.GetDateTimeOrNull(16),
                        TelegramUrl = r.GetStringOrNull(17),
                        WhatsAppUrl = r.GetStringOrNull(18),
                        WebsiteUrl = r.GetStringOrNull(19)
                    },
                    Lat = r.GetDecimalOrNull(20),
                    Lng = r.GetDecimalOrNull(21),
                    Price = r.GetDecimalOrNull(22),
                    SubscriptionBoostLevel = (PromotionTier?)r.GetInt16OrNull(23),
                    SubscriptionBoostExpiresAt = r.GetDateTimeOrNull(24),
                    PaidBoostLevel = (PromotionTier?)r.GetInt16OrNull(25),
                    PaidBoostExpiresAt = r.GetDateTimeOrNull(26),
                    ShippingEnabled = r.GetBooleanOrDefault(27),
                    ParcelSize = r.GetStringOrNull(28),
                    WeightKg = r.GetDecimalOrNull(29)
                },
                p => p.AddWithValue("@Id", id));

            if (product == null) return null;

            product.Media = await GetMediaAsync(id);
            return product;
        }
        public async Task<List<Product>> GetSimilarAsync(int categoryId, int excludeId, int count = 8) => await QueryAsync(@"
                SELECT TOP (@Count) p.Id,p.Name,p.Address,p.CreatedAt, COALESCE((SELECT TOP 1 pm.FilePath FROM ProductMedia pm WHERE pm.ProductId = p.Id ORDER BY pm.SortOrder),p.AvatarUrl) AS AvatarUrl, p.Price
                FROM Products p
                WHERE p.CategoryId = @CatId AND p.Id != @ExcId
                ORDER BY p.CreatedAt DESC",
            r => new Product { Id = r.GetInt32(0), Name = r.GetStringOrDefault(1), Address = r.GetStringOrNull(2), CreatedAt = r.GetDateTimeOrNull(3), AvatarUrl = r.GetStringOrNull(4), Price = r.GetDecimalOrNull(5) },
            p => { p.AddWithValue("@CatId", categoryId); p.AddWithValue("@ExcId", excludeId); p.AddWithValue("@Count", count); });
        public async Task<List<Product>> GetByUserAsync(int userId, string status = "active") => await QueryAsync(@"
            SELECT p.Id,p.Name,p.Address,p.CreatedAt,
                   COALESCE((SELECT TOP 1 pm.FilePath FROM ProductMedia pm WHERE pm.ProductId = p.Id ORDER BY pm.SortOrder),p.AvatarUrl) AS AvatarUrl,
                   p.Status,p.Price,ISNULL(p.ViewCount,0),
                   (SELECT COUNT(*) FROM Favourites WHERE ProductId = p.Id AND Can = 1) as FavCount,
                   (SELECT COUNT(*) FROM Favourites WHERE ProductId = p.Id AND Can = 0) as CartCount
            FROM Products p
            WHERE p.UserId = @UserId AND (p.Status = @Status)
            ORDER BY p.CreatedAt DESC",
            r => new Product { Id = r.GetInt32(0), Name = r.GetStringOrDefault(1), Address = r.GetStringOrNull(2), CreatedAt = r.GetDateTimeOrNull(3), AvatarUrl = r.GetStringOrNull(4), Status = r.IsDBNull(5) ? ProductStatus.Active : Enum.Parse<ProductStatus>(r.GetString(5), true), Price = r.GetDecimalOrNull(6), ViewCount = r.GetInt32(7), FavCount = r.GetInt32(8), CartCount = r.GetInt32(9) },
            p => { p.AddWithValue("@UserId", userId); p.AddWithValue("@Status", status); });
        public async Task UpdateAsync(Product product, Dictionary<int, string> paramValues)
        {
            _logger.LogInformation("ProductRepository.UpdateAsync: ProductId={ProductId}, UserId={UserId}, Address='{Address}', Lat={Lat}, Lng={Lng}", product.Id, product.UserId, product.Address, product.Lat, product.Lng);

            await ExecuteInTransactionAsync(async (conn, tx) =>
            {
                await using (var updateCmd = new SqlCommand(@"UPDATE Products
                                                      SET Name = @Name, Description = @Description, Qty = @Qty, Address = @Address,
                                                          CategoryId = @CategoryId, Lat = @Lat, Lng = @Lng, Price = @Price,
                                                          SubscriptionBoostLevel = @SubBoostLevel, SubscriptionBoostExpiresAt = @SubBoostExp,
                                                          ShippingEnabled = @ShippingEnabled, ParcelSize = @ParcelSize, WeightKg = @WeightKg
                                                      WHERE Id = @Id AND UserId = @UserId", conn, tx))
                {
                    updateCmd.Parameters.AddWithValue("@Name", product.Name);
                    updateCmd.Parameters.AddWithValue("@Description", (object?)product.Description ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@Qty", (object?)product.Qty ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@Address", (object?)product.Address ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@CategoryId", (object?)product.CategoryId ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@Lat", (object?)product.Lat ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@Lng", (object?)product.Lng ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@Price", (object?)product.Price ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@SubBoostLevel", (object?)(short?)product.SubscriptionBoostLevel ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@SubBoostExp", (object?)product.SubscriptionBoostExpiresAt ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@ShippingEnabled", product.ShippingEnabled);
                    updateCmd.Parameters.AddWithValue("@ParcelSize", (object?)product.ParcelSize ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@WeightKg", (object?)product.WeightKg ?? DBNull.Value);
                    updateCmd.Parameters.AddWithValue("@Id", product.Id);
                    updateCmd.Parameters.AddWithValue("@UserId", product.UserId!);
                    var rowsAffected = await updateCmd.ExecuteNonQueryAsync();
                    _logger.LogInformation("ProductRepository.UpdateAsync: ProductId={ProductId}, rows affected={RowsAffected}", product.Id, rowsAffected);
                }

                await using (var deleteCmd = new SqlCommand("DELETE FROM MapperProductParam WHERE ProductId = @Id", conn, tx))
                {
                    deleteCmd.Parameters.AddWithValue("@Id", product.Id);
                    await deleteCmd.ExecuteNonQueryAsync();
                }

                var rows = paramValues.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).Select(kv => new object?[] { product.Id, kv.Key, kv.Value });
                await ExecuteBatchInsertAsync(conn, tx, "MapperProductParam", ["ProductId", "ParamId", "Value"], rows);
            });
        }
        public async Task<Dictionary<string, int>> GetCountsByStatusAsync(int userId) => (await QueryAsync("SELECT Status, COUNT(*) FROM Products WHERE UserId = @UserId GROUP BY Status", r => (Status: r.GetString(0), Count: r.GetInt32(1)), p => p.AddWithValue("@UserId", userId))).ToDictionary(x => x.Status, x => x.Count);
        public async Task<Dictionary<int, string>> GetParamValuesAsync(int productId) => (await QueryAsync("SELECT ParamId, Value FROM MapperProductParam WHERE ProductId = @ProductId", r => (ParamId: r.GetInt32(0), Value: r.GetStringOrDefault(1)), p => p.AddWithValue("@ProductId", productId))).ToDictionary(x => x.ParamId, x => x.Value); 
        public async Task<bool> CompleteDealAsync(int productId, int sellerId, int buyerId, bool includeArchived = false, bool? withDelivery = null)
        {
            string completableStatuses = includeArchived ? "('Active', 'Archived')" : "('Active')";
            string imagePath = null;
            int qty = 0;
            decimal? price = 0;
            string delivery = "";
            await using var conn = await OpenConnectionAsync();
            await using var transaction = (SqlTransaction)await conn.BeginTransactionAsync();
            try
            {
                await using (var selectCmd = new SqlCommand($@"
                    SELECT p.AvatarUrl, p.Qty, p.Price,
                           (SELECT mpp.Value FROM MapperProductParam mpp INNER JOIN Parameters ps ON mpp.ParamId = ps.Id WHERE mpp.ProductId = p.Id AND ps.Name = 'With delivery') AS Delivery
                    FROM Products p
                    WHERE p.Id = @ProductId AND p.UserId = @SellerId AND p.Status IN {completableStatuses}", conn, transaction))
                {
                    selectCmd.Parameters.AddWithValue("@ProductId", productId);
                    selectCmd.Parameters.AddWithValue("@SellerId", sellerId);
                    await using (var reader = await selectCmd.ExecuteReaderAsync())
                    {
                        if (!await reader.ReadAsync()) { await transaction.RollbackAsync(); return false; }
                        imagePath = reader.GetStringOrNull(0);
                        qty = reader.GetInt32(1);
                        price = reader.GetDecimalOrNull(2) ?? 0;
                        delivery = reader.GetStringOrDefault(3);
                    }
                }
                await using (var updateCmd = new SqlCommand($"UPDATE Products SET Status = 'Succeeded',AvatarUrl = NULL,ArchivedAt = GETDATE() WHERE Id = @ProductId AND UserId = @SellerId AND Status IN {completableStatuses}", conn, transaction))
                {
                    updateCmd.Parameters.AddWithValue("@ProductId", productId);
                    updateCmd.Parameters.AddWithValue("@SellerId", sellerId);
                    var rowsAffected = await updateCmd.ExecuteNonQueryAsync();
                    if (rowsAffected == 0) { await transaction.RollbackAsync(); return false; }
                }
                await using (var insertCmd = new SqlCommand(@"INSERT INTO Orders (OrderStatus,CreatedAt,Delivery,Qty,Price,ProductId,UserId) VALUES (@OrderStatus,GETDATE(),@Delivery,@Qty,@Price,@ProductId,@BuyerId)", conn, transaction))
                {
                    var deliveryFlag = withDelivery
                        ?? (string.Equals(delivery?.Trim(), "true", StringComparison.OrdinalIgnoreCase) || delivery?.Trim() == "1");
                    insertCmd.Parameters.AddWithValue("@OrderStatus", 1);
                    insertCmd.Parameters.AddWithValue("@Delivery", deliveryFlag);
                    insertCmd.Parameters.AddWithValue("@Qty", qty);
                    insertCmd.Parameters.AddWithValue("@Price", price.Value);
                    insertCmd.Parameters.AddWithValue("@ProductId", productId);
                    insertCmd.Parameters.AddWithValue("@BuyerId", buyerId);
                    await insertCmd.ExecuteNonQueryAsync();
                }
                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
            if (!string.IsNullOrEmpty(imagePath))
                try { var fullPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", imagePath.TrimStart('/')); if (File.Exists(fullPath)) File.Delete(fullPath); ProductThumbnails.Delete(imagePath); } catch (Exception ex) { Console.Error.WriteLine(ex); }
            return true;
        }
        public async Task<bool> ReactivateProductAsync(int productId, int userId) => (await ExecuteAsync(@"UPDATE Products SET Status = 'Active',ArchivedAt = NULL,CreatedAt = SYSUTCDATETIME(),ExpiresAt = DATEADD(day,PublishDurationDays,SYSUTCDATETIME()) WHERE Id = @Id AND UserId = @UserId AND Status = 'Archived'", p => { p.AddWithValue("@Id", productId); p.AddWithValue("@UserId", userId); })) > 0;
        public async Task ArchiveProductsByUserAsync(int userId) => await ExecuteAsync(@"UPDATE Products SET Status = 'Archived',ArchivedAt = GETUTCDATE() WHERE UserId = @UserId AND Status != 'Archived'", p => p.AddWithValue("@UserId", userId));
        public async Task<IEnumerable<Product>> GetUserProductsByStatusAsync(int userId, string status) => await QueryAsync("SELECT * FROM Products WHERE UserId = @UserId AND Status = @Status ORDER BY CreatedAt DESC", r => MapProduct(r), p => { p.AddWithValue("@UserId", userId); p.AddWithValue("@Status", status); });
        private Product MapProduct(SqlDataReader reader) => new() { Id = reader.GetInt32(reader.GetOrdinal("Id")), UserId = reader.GetInt32(reader.GetOrdinal("UserId")), CategoryId = reader.GetInt32(reader.GetOrdinal("CategoryId")), Address = reader.GetString(reader.GetOrdinal("Address")), Name = reader.GetString(reader.GetOrdinal("Name")), Description = reader.GetStringOrNull(reader.GetOrdinal("Description")), Price = reader.GetDecimal(reader.GetOrdinal("Price")), AvatarUrl = reader.GetStringOrNull(reader.GetOrdinal("AvatarUrl")), CreatedAt = reader.GetDateTime(reader.GetOrdinal("CreatedAt")), Status = reader.IsDBNull(reader.GetOrdinal("Status")) ? ProductStatus.Active : Enum.Parse<ProductStatus>(reader.GetString(reader.GetOrdinal("Status"))), ArchivedAt = reader.GetDateTimeOrNull(reader.GetOrdinal("ArchivedAt")) };
        public async Task<bool> UpdateProductStatusAsync(int productId, ProductStatus status)
        {
            int rowsAffected = 0;
            await ExecuteInTransactionAsync(async (conn, tx) =>
            {
                await using var updateCmd = new SqlCommand("UPDATE Products SET Status = @Status WHERE Id = @Id", conn, tx);
                updateCmd.Parameters.AddWithValue("@Status", status.ToString());
                updateCmd.Parameters.AddWithValue("@Id", productId);
                rowsAffected = await updateCmd.ExecuteNonQueryAsync();
                await using var deleteCmd = new SqlCommand("DELETE FROM Favourites WHERE ProductId = @Id AND Can = 1", conn, tx);
                deleteCmd.Parameters.AddWithValue("@Id", productId);
                await deleteCmd.ExecuteNonQueryAsync();
            });
            return rowsAffected > 0;
        }
        public async Task<int> CreateAsync(Product product, Dictionary<int, string> paramValues, int publishDurationDays = 30)
        {
            if (!AdDurations.IsAccepted(publishDurationDays)) publishDurationDays = AdDurations.Default;

            _logger.LogInformation("ProductRepository.CreateAsync: UserId={UserId}, Address='{Address}', Lat={Lat}, Lng={Lng}", product.UserId, product.Address, product.Lat, product.Lng);

            return await ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var newId = await InsertProductCoreAsync(conn, tx, product, publishDurationDays);

                _logger.LogInformation("ProductRepository.CreateAsync: inserted product {ProductId} with Lat={Lat}, Lng={Lng}", newId, product.Lat, product.Lng);

                var rows = paramValues.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).Select(kv => new object?[] { newId, kv.Key, kv.Value });
                await ExecuteBatchInsertAsync(conn, tx, "MapperProductParam", new[] { "ProductId", "ParamId", "Value" }, rows);
                return newId;
            });
        }
        private static async Task<int> InsertProductCoreAsync(SqlConnection conn, SqlTransaction tx, Product product, int publishDurationDays)
        {
            await using var insertCmd = new SqlCommand(@"
                    DECLARE @new TABLE (Id int);
                    INSERT INTO Products (Name,Description,Qty,Address,CategoryId,UserId,AvatarUrl,CreatedAt,Status,PublishDurationDays,ExpiresAt,Lat,Lng,Price,
                                          SubscriptionBoostLevel,SubscriptionBoostExpiresAt,PaidBoostLevel,PaidBoostExpiresAt,ShippingEnabled,ParcelSize,WeightKg)
                    OUTPUT INSERTED.Id INTO @new
                    VALUES (@Name,@Description,@Qty,@Address,@CategoryId,@UserId,@AvatarUrl,GETDATE(),'Active',@Duration,DATEADD(DAY,@Duration,GETDATE()),@Lat,@Lng,@Price,
                            @SubBoostLevel,@SubBoostExp,@PaidBoostLevel,@PaidBoostExp,@ShippingEnabled,@ParcelSize,@WeightKg);
                    SELECT Id FROM @new;", conn, tx);
            insertCmd.Parameters.AddWithValue("@Name", product.Name);
            insertCmd.Parameters.AddWithValue("@Description", (object?)product.Description ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@Qty", (object?)product.Qty ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@Address", (object?)product.Address ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@CategoryId", (object?)product.CategoryId ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@UserId", product.UserId!);
            insertCmd.Parameters.AddWithValue("@AvatarUrl", (object?)product.AvatarUrl ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@Duration", publishDurationDays);
            insertCmd.Parameters.AddWithValue("@Lat", (object?)product.Lat ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@Lng", (object?)product.Lng ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@Price", (object?)product.Price ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@SubBoostLevel", (object?)(short?)product.SubscriptionBoostLevel ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@SubBoostExp", (object?)product.SubscriptionBoostExpiresAt ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@PaidBoostLevel", (object?)(short?)product.PaidBoostLevel ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@PaidBoostExp", (object?)product.PaidBoostExpiresAt ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@ShippingEnabled", product.ShippingEnabled);
            insertCmd.Parameters.AddWithValue("@ParcelSize", (object?)product.ParcelSize ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("@WeightKg", (object?)product.WeightKg ?? DBNull.Value);
            await using var reader = await insertCmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) throw new InvalidOperationException("INSERT INTO Products did not return an Id.");
            return reader.GetInt32(0);
        }
        public async Task<List<ProductMedia>> GetMediaAsync(int productId) => await QueryAsync("SELECT Id,FilePath,MediaType,SortOrder FROM ProductMedia WHERE ProductId = @Id ORDER BY SortOrder", r => new ProductMedia { Id = r.GetInt32(0), ProductId = productId, FilePath = r.GetString(1), MediaType = r.GetString(2), SortOrder = r.GetInt32(3) }, p => p.AddWithValue("@Id", productId));
        public async Task LoadMediaAsync(IEnumerable<Product> products)
        {
            var list = products.Where(p => p != null).ToList();
            if (list.Count == 0) return;

            var (inClause, parameters) = BuildInClause(list.Select(p => p.Id), "@mid");
            var rows = await QueryAsync(
                $"SELECT ProductId,Id,FilePath,MediaType,SortOrder FROM ProductMedia WHERE ProductId IN ({inClause}) ORDER BY ProductId,SortOrder",
                r => new ProductMedia
                {
                    ProductId = r.GetInt32(0),
                    Id = r.GetInt32(1),
                    FilePath = r.GetString(2),
                    MediaType = r.GetString(3),
                    SortOrder = r.GetInt32(4)
                },
                p => { foreach (var prm in parameters) p.Add(prm); });

            var byProduct = rows.GroupBy(m => m.ProductId).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var product in list)
                product.Media = byProduct.TryGetValue(product.Id, out var media) ? media : [];
        }
        public async Task SaveMediaAsync(int productId, List<ProductMedia> media)
        {
            if (media is null || media.Count == 0) return;
            await ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var rows = media.Select((m, i) => new object?[] { productId, m.FilePath, m.MediaType, i });
                await ExecuteBatchInsertAsync(conn, tx, "ProductMedia", new[] { "ProductId", "FilePath", "MediaType", "SortOrder" }, rows);
            });
        }
        public async Task DeleteMediaAsync(int productId)
        {
            var paths = await QueryAsync<string>("SELECT FilePath FROM ProductMedia WHERE ProductId = @Id", r => r.GetString(0), p => p.AddWithValue("@Id", productId));
            await ExecuteAsync("DELETE FROM ProductMedia WHERE ProductId = @Id", p => p.AddWithValue("@Id", productId));
            foreach (var path in paths)
                try { var full = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", path.TrimStart('/')); if (File.Exists(full)) File.Delete(full); ProductThumbnails.Delete(path); } catch (Exception ex) { Console.Error.WriteLine(ex); }
        }
        public async Task IncrementViewCountAsync(int productId) => await ExecuteAsync("UPDATE Products SET ViewCount = ViewCount + 1 WHERE Id = @Id", p => p.AddWithValue("@Id", productId));
        public async Task DeleteAsync(int productId) => await DeleteProductCascade(productId);
        private async Task DeleteProductCascade(int productId)
        {
            var deletedOptionParamIds = new List<int>();
            await ExecuteInTransactionAsync(async (conn, tx) =>
            {
                foreach (var sql in new[]
                                {
                    "INSERT INTO MediaDeletionQueue (FilePath) SELECT FilePath FROM ProductMedia WHERE ProductId = @Id AND FilePath LIKE '/img/products/%'",
                    "INSERT INTO MediaDeletionQueue (FilePath) SELECT AvatarUrl FROM Products WHERE Id = @Id AND AvatarUrl LIKE '/img/products/%'"
                })
                {
                    await using var queueCmd = new SqlCommand(sql, conn, tx);
                    queueCmd.Parameters.AddWithValue("@Id", productId);
                    await queueCmd.ExecuteNonQueryAsync();
                }

                // Delete unconfirmed select options that were used only by this product.
                // Confirmed options are kept (admin may have already approved them), and options
                // still referenced by other listings are left alone.
                await using var orphanCmd = new SqlCommand(@"SELECT so.Id, so.ParamId FROM SelectOptions so
                    INNER JOIN MapperProductParam mpp ON ',' + mpp.Value + ',' LIKE '%,' + CAST(so.Id AS VARCHAR) + ',%'
                    WHERE mpp.ProductId = @Id AND so.IsConf = 0
                      AND NOT EXISTS (SELECT 1 FROM MapperProductParam mpp2
                                      WHERE mpp2.ProductId != @Id AND ',' + mpp2.Value + ',' LIKE '%,' + CAST(so.Id AS VARCHAR) + ',%')", conn, tx);
                orphanCmd.Parameters.AddWithValue("@Id", productId);
                var orphanOptionIds = new List<int>();
                await using (var orphanReader = await orphanCmd.ExecuteReaderAsync())
                {
                    while (await orphanReader.ReadAsync())
                    {
                        orphanOptionIds.Add(orphanReader.GetInt32(0));
                        deletedOptionParamIds.Add(orphanReader.GetInt32(1));
                    }
                }

                if (orphanOptionIds.Count > 0)
                {
                    var (orphanInClause, orphanParams) = BuildInClause(orphanOptionIds, "@oid");
                    void AddOrphanParams(SqlCommand cmd)
                    {
                        foreach (var prm in orphanParams) cmd.Parameters.AddWithValue(prm.ParameterName, prm.Value);
                    }
                    await using (var relCmd = new SqlCommand($"DELETE FROM SelectOptionRelations WHERE ParentOptionId IN ({orphanInClause}) OR ChildOptionId IN ({orphanInClause})", conn, tx))
                    {
                        AddOrphanParams(relCmd);
                        await relCmd.ExecuteNonQueryAsync();
                    }
                    await using (var optDelCmd = new SqlCommand($"DELETE FROM SelectOptions WHERE Id IN ({orphanInClause})", conn, tx))
                    {
                        AddOrphanParams(optDelCmd);
                        await optDelCmd.ExecuteNonQueryAsync();
                    }
                }

                var deleteSteps = new[]
                {
                    "DELETE FROM Messages WHERE ConversationId IN (SELECT Id FROM Conversations WHERE ProductId = @Id)",
                    "DELETE FROM Conversations WHERE ProductId = @Id",
                    "DELETE FROM ProductMedia WHERE ProductId = @Id",
                    "DELETE FROM MapperProductParam WHERE ProductId = @Id",
                    "DELETE FROM Favourites WHERE ProductId = @Id",
                    "DELETE FROM Reports WHERE ProductId = @Id",
                    "DELETE FROM Notifications WHERE ProductId = @Id",
                    "DELETE FROM Reviews WHERE ProductId = @Id",
                    "DELETE FROM Orders WHERE ProductId = @Id",
                    "UPDATE PointsLedgerEntries SET Status = 'Rejected', ConfirmedAt = SYSUTCDATETIME() WHERE Status = 'Pending' AND SourceProductId = @Id",
                    "UPDATE PointsLedgerEntries SET SourceProductId = NULL WHERE SourceProductId = @Id",
                    "DELETE FROM ShipmentEvents WHERE ShipmentId IN (SELECT s.Id FROM Shipments s JOIN ShipmentRequests r ON r.Id = s.RequestId WHERE r.ProductId = @Id)",
                    "DELETE FROM Shipments WHERE RequestId IN (SELECT Id FROM ShipmentRequests WHERE ProductId = @Id)",
                    "DELETE FROM ShipmentRequests WHERE ProductId = @Id",
                    "DELETE FROM Products WHERE Id = @Id"
                };

                foreach (var sql in deleteSteps)
                {
                    await using var cmd = new SqlCommand(sql, conn, tx);
                    cmd.Parameters.AddWithValue("@Id", productId);
                    await cmd.ExecuteNonQueryAsync();
                }
            });

            if (deletedOptionParamIds.Count == 0) return;

            foreach (var paramId in deletedOptionParamIds.Distinct())
                foreach (var lang in new[] { "en", "lv", "ru" })
                    _cache.Remove($"select_options_{paramId}_{lang}");

            var cacheVersion = _cache.TryGetValue("select_options_cache_version", out int version) ? version : 0;
            _cache.Set("select_options_cache_version", cacheVersion + 1);
        }
        public async Task<(List<AdminConfOptionRow> Items, int TotalCount)> GetUnconfirmedOptionsAsync()
        {
            var items = new List<AdminConfOptionRow>();
            int totalCount = 0;
            await using var conn = await OpenConnectionAsync();
            var sql = @"SELECT COUNT(*) 
            FROM dbo.SelectOptions so 
            INNER JOIN dbo.MapperProductParam mpp ON ',' + mpp.Value + ',' LIKE '%,' + CAST(so.Id AS VARCHAR) + ',%' 
            INNER JOIN dbo.Products p ON mpp.ProductId = p.Id 
            WHERE so.IsConf = 0;

            SELECT so.Id AS OptionId, so.Value AS OptionValue, so.ValueLV AS OptionValueLV, so.ValueRU AS OptionValueRU,
                   p.Id AS ProductId, p.Name AS ProductName, p.CreatedAt AS CreatedAt,
                   u.Id AS UserId, u.UserName AS UserName,
                   c.Id AS CategoryId, c.Name AS CategoryName, c.NameLV AS CategoryNameLV, c.NameRU AS CategoryNameRU,
                   p2.Name AS ParameterName, p2.NameLV AS ParameterNameLV, p2.NameRU AS ParameterNameRU
            FROM dbo.SelectOptions so
            INNER JOIN dbo.MapperProductParam mpp ON ',' + mpp.Value + ',' LIKE '%,' + CAST(so.Id AS VARCHAR) + ',%'
            INNER JOIN dbo.Products p ON mpp.ProductId = p.Id
            INNER JOIN dbo.Users u ON p.UserId = u.Id
            INNER JOIN dbo.Category c ON p.CategoryId = c.Id
            INNER JOIN dbo.Parameters p2 ON so.ParamId = p2.Id
            WHERE so.IsConf = 0;";
            await using var cmd = new SqlCommand(sql, conn);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) totalCount = r.GetInt32(0);
            await r.NextResultAsync();
            while (await r.ReadAsync())
                items.Add(new AdminConfOptionRow { OptionId = r.GetInt32(0), OptionValue = r.GetStringOrDefault(1), OptionValueLV = r.GetStringOrDefault(2), OptionValueRU = r.GetStringOrDefault(3), ProductId = r.GetInt32(4), ProductName = r.GetStringOrDefault(5), CreatedAt = r.GetDateTimeOrNull(6), UserId = r.GetInt32(7), UserName = r.GetStringOrDefault(8), CategoryId = r.GetInt32(9),
                    CategoryName = r.GetStringOrDefault(10), CategoryNameLV = r.GetStringOrDefault(11), CategoryNameRU = r.GetStringOrDefault(12), ParameterName = r.GetStringOrDefault(13), ParameterNameLV = r.GetStringOrDefault(14), ParameterNameRU = r.GetStringOrDefault(15)});
            return (items, totalCount);
        }
        public async Task<bool> ApproveSelectOptionAsync(int optionId)
        {
            var paramId = (await QueryAsync<int?>(
                "UPDATE SelectOptions SET IsConf = 1 OUTPUT INSERTED.ParamId WHERE Id = @Id",
                r => r.GetInt32OrNull(0),
                p => p.AddWithValue("@Id", optionId))).FirstOrDefault();

            if (!paramId.HasValue) return false;

            foreach (var lang in new[] { "en", "lv", "ru" })
                _cache.Remove($"select_options_{paramId.Value}_{lang}");

            var cacheVersion = _cache.TryGetValue("select_options_cache_version", out int version) ? version : 0;
            _cache.Set("select_options_cache_version", cacheVersion + 1);

            return true;
        }
        public async Task<bool> RejectProductAndOptionAsync(int optionId, int productId)
        {
            try
            {
                await ExecuteInTransactionAsync(async (conn, tx) =>
                {
                    await using var productCmd = new SqlCommand("UPDATE Products SET Status = 'Rejected' WHERE Id = @ProductId", conn, tx);
                    productCmd.Parameters.AddWithValue("@ProductId", productId);
                    await productCmd.ExecuteNonQueryAsync();
                    await using var optionCmd = new SqlCommand("DELETE FROM SelectOptions WHERE Id = @OptionId", conn, tx);
                    optionCmd.Parameters.AddWithValue("@OptionId", optionId);
                    await optionCmd.ExecuteNonQueryAsync();
                });
                return true;
            }
            catch { return false; }
        }
        public async Task<int> RecalculateModerationScoreAsync(int productId)
        {
            await using var conn = await OpenConnectionAsync();
            return await RecalculateModerationScoreCoreAsync(conn, null, productId);
        }
        private static async Task<int> RecalculateModerationScoreCoreAsync(SqlConnection conn, SqlTransaction? tx, int productId)
        {
            await using var cmd = new SqlCommand(@"DECLARE @out TABLE (Score int);
                ;WITH UnconfirmedCount AS (SELECT COUNT(*) AS Cnt FROM MapperProductParam mpp JOIN SelectOptions so ON TRY_CAST(mpp.Value AS int) = so.Id JOIN Parameters pa ON pa.Id = mpp.ParamId AND pa.Type IN (2,4,8) WHERE mpp.ProductId = @Id AND so.IsConf = 0)
                UPDATE p SET ModerationScore = (SELECT Cnt FROM UnconfirmedCount),Status = CASE WHEN (SELECT Cnt FROM UnconfirmedCount) >= 5 THEN 'Moderation' ELSE Status END
                OUTPUT INSERTED.ModerationScore INTO @out
                FROM Products p WHERE p.Id = @Id;
                SELECT Score FROM @out;", conn, tx);
            cmd.Parameters.AddWithValue("@Id", productId);
            await using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync()) return reader.GetInt32(0);
            return 0;
        }
        public async Task<List<int>> CreateImportedListingsAsync(int userId, List<ImportListing> listings, string lang = "lv")
        {
            if (listings.Count == 0) return [];
            var optionCache = new Dictionary<(int ParamId, string Text), int>();

            return await ExecuteInTransactionAsync(async (conn, tx) =>
            {
                var ids = new List<int>(listings.Count);
                foreach (var listing in listings)
                {
                    foreach (var key in listing.ParamValues.Where(kv => kv.Value.StartsWith("new:")).Select(kv => kv.Key).ToList())
                    {
                        var text = listing.ParamValues[key][4..];
                        if (!optionCache.TryGetValue((key, text.ToLowerInvariant()), out var optId))
                        {
                            optId = await _selectOptions.FindIdAsync(conn, tx, key, text, lang)
                                    ?? await _selectOptions.CreateAsync(conn, tx, key, text);
                            optionCache[(key, text.ToLowerInvariant())] = optId;
                        }
                        listing.ParamValues[key] = optId.ToString();
                    }

                    var id = await InsertProductCoreAsync(conn, tx, listing.Product, listing.PublishDurationDays);

                    var paramRows = listing.ParamValues.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).Select(kv => new object?[] { id, kv.Key, kv.Value });
                    await ExecuteBatchInsertAsync(conn, tx, "MapperProductParam", ["ProductId", "ParamId", "Value"], paramRows);

                    if (listing.Media.Count > 0)
                    {
                        var mediaRows = listing.Media.Select((m, i) => new object?[] { id, m.FilePath, m.MediaType, i });
                        await ExecuteBatchInsertAsync(conn, tx, "ProductMedia", ["ProductId", "FilePath", "MediaType", "SortOrder"], mediaRows);
                    }

                    await RecalculateModerationScoreCoreAsync(conn, tx, id);
                    await _pointsLedger.RecordListingPostedAsync(conn, tx, userId, id);
                    ids.Add(id);
                }
                return ids;
            });
        }
        public async Task<List<ExportListing>> GetListingsForExportAsync(int userId, int categoryId, string lang)
        {
            var products = new List<(int Id, string Name, string? Description, int? Qty, string? Address, decimal? Price, int Duration, string? AvatarUrl)>();
            var paramRows = new List<(int ProductId, int ParamId, string Value, int? Type)>();
            var mediaRows = new List<(int ProductId, string FilePath, string MediaType)>();

            await using var conn = await OpenConnectionAsync();
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
            try
            {
                await using (var prodCmd = new SqlCommand(
                    @"SELECT Id, Name, Description, Qty, Address, Price, PublishDurationDays, AvatarUrl
                      FROM Products
                      WHERE UserId = @UserId AND CategoryId = @CategoryId AND (Status = 'Active' OR Status IS NULL)
                      ORDER BY Id", conn, tx))
                {
                    prodCmd.Parameters.AddWithValue("@UserId", userId);
                    prodCmd.Parameters.AddWithValue("@CategoryId", categoryId);
                    await using var r = await prodCmd.ExecuteReaderAsync();
                    while (await r.ReadAsync())
                        products.Add((r.GetInt32(0), r.GetStringOrDefault(1), r.GetStringOrNull(2), r.GetInt32OrNull(3), r.GetStringOrNull(4), r.GetDecimalOrNull(5), r.GetInt32OrDefault(6), r.GetStringOrNull(7)));
                }

                if (products.Count > 0)
                {
                    var (inClause, pars) = BuildInClause(products.Select(p => p.Id), "@pid");
                    await using (var paramCmd = new SqlCommand(
                        $@"SELECT m.ProductId, m.ParamId, m.Value, p.Type
                           FROM MapperProductParam m JOIN Parameters p ON p.Id = m.ParamId
                           WHERE m.ProductId IN ({inClause})", conn, tx))
                    {
                        foreach (var prm in pars) paramCmd.Parameters.Add(prm);
                        await using var r = await paramCmd.ExecuteReaderAsync();
                        while (await r.ReadAsync())
                            paramRows.Add((r.GetInt32(0), r.GetInt32(1), r.GetStringOrDefault(2), r.GetInt32OrNull(3)));
                    }
                    await using (var mediaCmd = new SqlCommand(
                        $@"SELECT ProductId, FilePath, MediaType FROM ProductMedia WHERE ProductId IN ({inClause}) ORDER BY ProductId, SortOrder", conn, tx))
                    {
                        foreach (var prm in pars) mediaCmd.Parameters.Add(prm);
                        await using var r = await mediaCmd.ExecuteReaderAsync();
                        while (await r.ReadAsync())
                            mediaRows.Add((r.GetInt32(0), r.GetString(1), r.GetStringOrDefault(2, "image")));
                    }
                }
                await tx.CommitAsync();
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }

            var selectParamIds = paramRows.Where(x => x.Type == 2 || x.Type == 4 || x.Type == 8).Select(x => x.ParamId).Distinct().ToList();
            var colorParamIds = paramRows.Where(x => x.Type == 6).Select(x => x.ParamId).Distinct().ToList();
            var options = selectParamIds.Count > 0
                ? await LoadSelectOptionsDictionaryAsync(selectParamIds)
                : new Dictionary<int, (string Value, string ValueLV, string ValueRU)>();
            var colors = colorParamIds.Count > 0
                ? await LoadColorOptionsDictionaryAsync(colorParamIds)
                : new Dictionary<int, (string Name, string NameLV, string NameRU, string Hex)>();

            var result = new List<ExportListing>(products.Count);
            foreach (var p in products)
            {
                var values = new Dictionary<int, string>();
                var multiValues = new Dictionary<int, List<string>>();
                foreach (var row in paramRows.Where(x => x.ProductId == p.Id))
                {
                    string text;
                    if (row.Type == 2 || row.Type == 8) text = ResolveOptionTextFromDictionary(row.Value, options, lang);
                    else if (row.Type == 4)
                    {
                        var texts = row.Value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(id => ResolveOptionTextFromDictionary(id, options, lang));
                        if (!multiValues.ContainsKey(row.ParamId)) multiValues[row.ParamId] = [];
                        multiValues[row.ParamId].AddRange(texts);
                        continue;
                    }
                    else if (row.Type == 6) text = int.TryParse(row.Value, out int colorId) && colors.TryGetValue(colorId, out var c) ? Resolve(lang, c.Name, c.NameLV, c.NameRU) : row.Value;
                    else if (row.Type == 3) text = bool.TryParse(row.Value, out var b) && b ? "TRUE" : "FALSE";
                    else text = row.Value;
                    values[row.ParamId] = text;
                }
                foreach (var (paramId, list) in multiValues) values[paramId] = string.Join(", ", list);

                var photoUrls = mediaRows.Where(m => m.ProductId == p.Id && m.MediaType == "image").Select(m => m.FilePath).ToList();
                if (photoUrls.Count == 0 && !string.IsNullOrWhiteSpace(p.AvatarUrl) && p.AvatarUrl.StartsWith('/')) photoUrls = [p.AvatarUrl];

                result.Add(new ExportListing(p.Id, p.Name, p.Description, p.Qty, p.Address, p.Price, p.Duration, values, photoUrls));
            }
            return result;
        }
        public async Task<List<int>> GetFavouriteSubscriberIdsAsync(int productId, int excludeUserId) => await QueryAsync("SELECT DISTINCT UserId FROM Favourites WHERE ProductId = @ProductId AND Can = 1 AND UserId != @ExcludeUserId", r => r.GetInt32(0), p => { p.AddWithValue("@ProductId", productId); p.AddWithValue("@ExcludeUserId", excludeUserId); });
        public async Task<List<Product>> GetPurchasedByUserAsync(int userId) => await QueryAsync(@"SELECT p.Id,p.Name,p.Address,p.CreatedAt,COALESCE((SELECT TOP 1 pm.FilePath FROM ProductMedia pm WHERE pm.ProductId = p.Id ORDER BY pm.SortOrder),p.AvatarUrl) AS AvatarUrl,p.Status,o.Price AS Price FROM Products p INNER JOIN (SELECT ProductId,Price,CreatedAt,ROW_NUMBER() OVER (PARTITION BY ProductId ORDER BY CreatedAt DESC) AS rn FROM Orders WHERE UserId = @UserId AND OrderStatus = 1) o ON o.ProductId = p.Id AND o.rn = 1 ORDER BY o.CreatedAt DESC", r => new Product { Id = r.GetInt32(0), Name = r.GetStringOrDefault(1), Address = r.GetStringOrNull(2), CreatedAt = r.GetDateTimeOrNull(3), AvatarUrl = r.GetStringOrNull(4), Status = ProductStatus.Succeeded, Price = r.GetDecimalOrNull(6) }, p => p.AddWithValue("@UserId", userId));
        public async Task<int> GetPurchasedConversationCountAsync(int userId) => (await QueryAsync<int>(@"SELECT COUNT(DISTINCT p.Id) FROM Products p JOIN Conversations conv ON conv.ProductId = p.Id AND conv.IsSystem = 1 AND conv.BuyerId = @UserId WHERE p.Status = 'Succeeded'", r => r.GetInt32(0), p => p.AddWithValue("@UserId", userId)))[0];
        public async Task DeleteSpecificMediaAsync(IEnumerable<int> mediaIds)
        {
            var ids = mediaIds.ToList();
            if (ids.Count == 0) return;

            const int chunkSize = 2000;
            var allPaths = new List<string>();

            foreach (var chunk in ids.Chunk(chunkSize))
            {
                var (sql, parameters) = BuildInClause(chunk, "@id");
                var paths = await QueryAsync<string>($"SELECT FilePath FROM ProductMedia WHERE Id IN ({sql})", r => r.GetString(0), p => { foreach (var prm in parameters) p.Add(prm); });
                allPaths.AddRange(paths);
            }

            await ExecuteInTransactionAsync(async (conn, tx) =>
            {
                foreach (var chunk in ids.Chunk(chunkSize))
                {
                    var (sql, parameters) = BuildInClause(chunk, "@id");
                    await using var cmd = new SqlCommand($"DELETE FROM ProductMedia WHERE Id IN ({sql})", conn, tx);
                    foreach (var prm in parameters) cmd.Parameters.Add(prm);
                    await cmd.ExecuteNonQueryAsync();
                }

                if (allPaths.Count > 0) await ExecuteBatchInsertAsync(conn, tx, "MediaDeletionQueue", ["FilePath"], allPaths.Select(p => new object?[] { p }));
            });
        }
        public async Task<int> ProcessMediaDeletionQueueAsync()
        {
            var pendingItems = new List<(int Id, string FilePath)>();

            await ExecuteInTransactionAsync(async (conn, tx) =>
            {
                await using var selectCmd = new SqlCommand(@"SELECT Id, FilePath FROM MediaDeletionQueue WITH (UPDLOCK, ROWLOCK) WHERE Status = 0", conn, tx);
                await using var reader = await selectCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync()) pendingItems.Add((reader.GetInt32(0), reader.GetString(1)));
                await reader.CloseAsync();

                if (pendingItems.Count == 0) return;

                var ids = pendingItems.Select(x => x.Id).ToList();
                var (inClause, parameters) = BuildInClause(ids, "@id");
                await using var updateCmd = new SqlCommand($"UPDATE MediaDeletionQueue SET Status = 1, ProcessedAt = GETUTCDATE() WHERE Id IN ({inClause})", conn, tx);
                foreach (var p in parameters) updateCmd.Parameters.Add(p);
                await updateCmd.ExecuteNonQueryAsync();
            });

            int successCount = 0;
            foreach (var (id, filePath) in pendingItems)
                try
                {
                    var fullPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", filePath.TrimStart('/'));
                    if (File.Exists(fullPath)) File.Delete(fullPath);
                    ProductThumbnails.Delete(filePath);
                    successCount++;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); }

            await ExecuteAsync("DELETE FROM MediaDeletionQueue WHERE Status = 1");

            return successCount;
        }
        public async Task<bool> HasActiveShipmentAsync(int productId) => (await QueryAsync<int>(@"SELECT COUNT(*) FROM ShipmentRequests r LEFT JOIN Shipments s ON s.RequestId = r.Id
                                            WHERE r.ProductId = @Id AND r.Status = 'Paid' AND (s.Id IS NULL OR s.Status NOT IN ('Delivered', 'Returned', 'Failed'))",
                                            r => r.GetInt32(0), p => p.AddWithValue("@Id", productId)))[0] > 0;
        public async Task UpdatePublishDurationAsync(int productId, int userId, int days) => await ExecuteAsync(@"UPDATE Products SET PublishDurationDays = @D,ExpiresAt = DATEADD(DAY,@D,GETDATE()) WHERE Id = @Id AND UserId = @UserId", p => { p.AddWithValue("@D", days); p.AddWithValue("@Id", productId); p.AddWithValue("@UserId", userId); });
        public async Task<List<int>> GetSubscriberIdsExcludingAsync(int sellerId, int excludeBuyerId) => await QueryAsync("SELECT FollowerId FROM Subscriptions WHERE FollowingId = @SellerId AND FollowerId != @BuyerId", r => r.GetInt32(0), p => { p.AddWithValue("@SellerId", sellerId); p.AddWithValue("@BuyerId", excludeBuyerId); });
        public async Task<int> ArchiveExpiredProductsAsync() => await ExecuteAsync(@"UPDATE Products SET Status = 'Archived' WHERE Status = 'Active' AND ((ExpiresAt IS NOT NULL AND ExpiresAt < GETDATE()) OR (ExpiresAt IS NULL AND DATEADD(DAY, PublishDurationDays, CreatedAt) < GETDATE()))");
        public async Task<List<(int Id, int UserId, string Name)>> GetProductsExpiringSoonAsync() => await QueryAsync(@"SELECT p.Id, p.UserId, p.Name FROM Products p WHERE p.Status = 'active' AND p.ExpiresAt IS NOT NULL AND p.ExpiresAt > SYSUTCDATETIME() AND p.ExpiresAt <= DATEADD(HOUR, 24, SYSUTCDATETIME())", r => (Id: r.GetInt32(0), UserId: r.GetInt32(1), Name: r.GetStringOrDefault(2)));
        public async Task<List<(int Id, DateTime? CreatedAt)>> GetActiveForSitemapAsync() => await QueryAsync("SELECT Id, CreatedAt FROM Products WHERE (Status = 'active' OR Status IS NULL) ORDER BY Id", r => (Id: r.GetInt32(0), CreatedAt: r.GetDateTimeOrNull(1)));
        public async Task<int> RewriteImagePathAsync(string oldPath, string newPath) => await ExecuteAsync(@"UPDATE ProductMedia SET FilePath = @NewPath WHERE FilePath = @OldPath; UPDATE Products SET AvatarUrl = @NewPath WHERE AvatarUrl = @OldPath;", p => { p.AddWithValue("@OldPath", oldPath); p.AddWithValue("@NewPath", newPath); });
    }
}