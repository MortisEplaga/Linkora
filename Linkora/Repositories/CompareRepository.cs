using Linkora.Models;

namespace Linkora.Repositories
{
    public class CompareRepository : SqlRepositoryBase, ICompareRepository
    {
        public CompareRepository(IConfiguration config) : base(config) { }
        public async Task<CompareData> GetCompareDataAsync(int userId, string lang)
        {
            var result = new CompareData();

            var products = await QueryAsync(
                @"SELECT p.Id, p.Name, p.Address, p.CreatedAt,
                  COALESCE((SELECT TOP 1 pm.FilePath FROM ProductMedia pm WHERE pm.ProductId = p.Id ORDER BY pm.SortOrder),p.AvatarUrl) AS AvatarUrl,
                  (SELECT COUNT(*) FROM ProductMedia pm2 WHERE pm2.ProductId = p.Id) AS MediaCount, p.Price,
                  cat.Name AS CategoryName, cat.NameLV AS CategoryNameLV, cat.NameRU AS CategoryNameRU, u.UserName
                  FROM Favourites f
                  JOIN Products p ON p.Id = f.ProductId
                  LEFT JOIN Category cat ON cat.Id = p.CategoryId
                  LEFT JOIN Users u ON u.Id = p.UserId
                  WHERE f.UserId = @U AND f.Can = 0
                  ORDER BY f.Id",
                r =>
                {
                    var catNameEn = r.GetStringOrDefault(7);
                    return new CompareProduct
                    {
                        Id = r.GetInt32(0),
                        Name = r.GetStringOrDefault(1),
                        Address = r.GetStringOrNull(2),
                        CreatedAt = r.GetDateTimeOrNull(3),
                        AvatarUrl = r.GetStringOrNull(4),
                        MediaCount = r.GetInt32OrDefault(5),
                        Price = r.GetDecimalOrNull(6),
                        CategoryName = Resolve(lang, catNameEn, r.IsDBNull(8) ? catNameEn : r.GetString(8), r.IsDBNull(9) ? catNameEn : r.GetString(9)),
                        SellerName = r.GetStringOrNull(10),
                    };
                },
                p => p.AddWithValue("@U", userId));

            result.Products.AddRange(products);

            if (result.Products.Count == 0) return result;

            var productIds = result.Products.Select(p => p.Id).ToList();
            var (mediaInClause, mediaParams) = BuildInClause(productIds, "@pm");
            var mediaRows = await QueryAsync(
                $@"SELECT ProductId, Id, FilePath, MediaType, SortOrder
                   FROM ProductMedia
                   WHERE ProductId IN ({mediaInClause})
                   ORDER BY ProductId, SortOrder",
                r => new ProductMedia
                {
                    ProductId = r.GetInt32(0),
                    Id = r.GetInt32(1),
                    FilePath = r.GetString(2),
                    MediaType = r.GetString(3),
                    SortOrder = r.GetInt32(4)
                },
                p => { foreach (var prm in mediaParams) p.Add(prm); });

            var mediaByProduct = mediaRows.GroupBy(m => m.ProductId).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var compareProduct in result.Products)
                compareProduct.Media = mediaByProduct.TryGetValue(compareProduct.Id, out var productMedia) ? productMedia : [];

            var (productInClause, productParams) = BuildInClause(productIds, "@p");

            var paramRows = await QueryAsync(
                $@"SELECT mpp.ProductId, p.Id AS ParamId, p.Name, p.NameLV, p.NameRU, p.Type, mpp.Value,
                   co.Name AS ColorName, co.NameLV AS ColorNameLV, co.NameRU AS ColorNameRU
                   FROM MapperProductParam mpp
                   JOIN Parameters p ON p.Id = mpp.ParamId
                   LEFT JOIN ColorOptions co ON p.Type = 6 AND TRY_CAST(mpp.Value AS int) = co.Id
                   WHERE mpp.ProductId IN ({productInClause})
                   ORDER BY p.Name",
                r => (
                    ProductId: r.GetInt32(0),
                    ParamId: r.GetInt32(1),
                    NameEn: r.GetString(2),
                    NameLv: r.IsDBNull(3) ? r.GetString(2) : r.GetString(3),
                    NameRu: r.IsDBNull(4) ? r.GetString(2) : r.GetString(4),
                    ParamType: r.GetInt32OrNull(5),
                    RawValue: r.GetStringOrDefault(6),
                    ColorNameEn: r.GetStringOrNull(7),
                    ColorNameLv: r.GetStringOrNull(8),
                    ColorNameRu: r.GetStringOrNull(9)
                ),
                p => { foreach (var prm in productParams) p.Add(prm); });

            var selectParamIds = paramRows
                .Where(x => x.ParamType == 2 || x.ParamType == 4 || x.ParamType == 8)
                .Select(x => x.ParamId)
                .Distinct()
                .ToList();

            var selectOptionsDict = selectParamIds.Count > 0
                ? await LoadSelectOptionsDictionaryAsync(selectParamIds)
                : new Dictionary<int, (string Value, string ValueLV, string ValueRU)>();

            foreach (var row in paramRows)
            {
                result.ParamLabels[row.ParamId] = Resolve(lang, row.NameEn, row.NameLv, row.NameRu);

                var rawValue = row.RawValue;
                string value;

                if (row.ParamType == 4)
                {
                    var texts = new List<string>();
                    foreach (var idStr in rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries))
                        if (int.TryParse(idStr.Trim(), out int optId) && selectOptionsDict.TryGetValue(optId, out var textsTuple))
                            texts.Add(Resolve(lang, textsTuple.Value, textsTuple.ValueLV, textsTuple.ValueRU));
                        else texts.Add(idStr);

                    value = string.Join(", ", texts);
                }
                else if (row.ParamType == 2 || row.ParamType == 8)
                    if (int.TryParse(rawValue, out int optId) && selectOptionsDict.TryGetValue(optId, out var textsTuple))
                        value = Resolve(lang, textsTuple.Value, textsTuple.ValueLV, textsTuple.ValueRU);
                    else value = rawValue;
                else if (row.ParamType == 6)
                    if (row.ColorNameEn == null) value = rawValue;
                    else
                    {
                        if (lang == "lv" && row.ColorNameLv != null) value = row.ColorNameLv;
                        else if (lang == "ru" && row.ColorNameRu != null) value = row.ColorNameRu;
                        else value = row.ColorNameEn;
                    }
                else value = rawValue;

                if (!result.ParamMatrix.ContainsKey(row.ParamId)) result.ParamMatrix[row.ParamId] = [];

                result.ParamMatrix[row.ParamId][row.ProductId] = value;
            }

            result.AllParamIds = result.ParamMatrix.Keys.OrderBy(id => result.ParamLabels[id]).ToList();
            return result;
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
    }
}