using Linkora.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace Linkora.Repositories
{
    public class CategoryRepository : SqlRepositoryBase, ICategoryRepository
    {
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IMemoryCache _cache;
        private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);
        private int SelectOptionsCacheVersion => _cache.TryGetValue("select_options_cache_version", out int version) ? version : 0;
        public CategoryRepository(IConfiguration configuration, IHttpContextAccessor httpContextAccessor, IMemoryCache cache) : base(configuration)
        {
            _httpContextAccessor = httpContextAccessor;
            _cache = cache;
        }
        private Category MapRow(SqlDataReader reader)
        {
            var nameEn = reader.GetString(reader.GetOrdinal("Name"));
            var nameLv = reader.GetStringOrNull(reader.GetOrdinal("NameLV"));
            var nameRu = reader.GetStringOrNull(reader.GetOrdinal("NameRU"));
            return new Category
            {
                Id = reader.GetInt32(reader.GetOrdinal("Id")),
                ParentId = reader.GetInt32OrNull(reader.GetOrdinal("ParentId")),
                Name = Resolve(_httpContextAccessor.HttpContext.GetLang(), nameEn, nameLv, nameRu),
                NameEn = nameEn,
                NameLV = nameLv,
                NameRU = nameRu,
                HasPrice = reader.GetBooleanOrDefault(reader.GetOrdinal("HasPrice")),
            };
        }
        private Param MapPRow(SqlDataReader reader)
        {
            var nameEn = reader.GetString(reader.GetOrdinal("Name"));
            return new Param
            {
                Id = reader.GetInt32(reader.GetOrdinal("Id")),
                CategoryId = reader.GetInt32OrNull(reader.GetOrdinal("CategoryId")),
                Name = Resolve(_httpContextAccessor.HttpContext.GetLang(), nameEn, reader.GetStringOrNull(reader.GetOrdinal("NameLV")), reader.GetStringOrNull(reader.GetOrdinal("NameRU"))),
                NameEn = nameEn,
                Type = reader.GetInt32OrDefault(reader.GetOrdinal("Type")),
            };
        }
        public async Task<List<Category>> GetAllAsync()
        {
            var cacheKey = $"categories_all_{_httpContextAccessor.HttpContext.GetLang()}";
            if (_cache.TryGetValue(cacheKey, out List<Category> cached)) return cached;

            var result = await QueryAsync("SELECT Id, ParentId, Name, HasPrice, NameLV, NameRU FROM Category", MapRow);
            _cache.Set(cacheKey, result, TimeSpan.FromMinutes(30));
            return result;
        }
        public async Task<Category?> GetByIdAsync(int id) => await QuerySingleAsync("SELECT Id, ParentId, Name, HasPrice, NameLV, NameRU FROM Category WHERE Id = @Id", MapRow, p => p.AddWithValue("@Id", id));
        public async Task<List<Category>> GetChildrenAsync(int parentId) => await QueryAsync(@"
            SELECT c.Id, c.ParentId, c.Name, c.HasPrice, c.NameLV, c.NameRU, COUNT(p.Id) AS ListingCount
            FROM Category c
            LEFT JOIN CategoryClosure cc ON cc.AncestorId = c.Id
            LEFT JOIN Products p ON p.CategoryId = cc.DescendantId
                AND (p.Status = 'active' OR p.Status IS NULL)
            WHERE c.ParentId = @ParentId
            GROUP BY c.Id, c.ParentId, c.Name, c.HasPrice, c.NameLV, c.NameRU
            ORDER BY c.Id", r =>
            {
                var category = MapRow(r);
                category.ListingCount = r.GetInt32(r.GetOrdinal("ListingCount"));
                return category;
            }, p => p.AddWithValue("@ParentId", parentId));
        public async Task<List<Category>> GetBreadcrumbAsync(int rootCategoryId, bool includeSelf = false)
        {
            var cacheKey = $"cat_breadcrumb_{rootCategoryId}_{_httpContextAccessor.HttpContext.GetLang()}";

            if (_cache.TryGetValue(cacheKey, out List<Category>? cached) && cached != null) return cached;

            var result = await QueryAsync(@"SELECT c.Id, c.ParentId, c.Name, c.HasPrice, c.NameLV, c.NameRU
                                            FROM CategoryClosure cc
                                            INNER JOIN Category c ON c.Id = cc.AncestorId
                                            WHERE cc.DescendantId = @RootId
                                            ORDER BY cc.Depth DESC", MapRow, p => { p.AddWithValue("@RootId", rootCategoryId); });

            _cache.Set(cacheKey, result, CacheDuration);
            return result;
        }
        public async Task<List<Parameter>> GetParametersAsync(IEnumerable<int> categoryIds, bool forFilter = false)
        {
            var idList = categoryIds.OrderBy(x => x).ToList();
            if (idList.Count == 0) return [];

            var cacheKey = $"cat_params_{string.Join(",", idList)}_{_httpContextAccessor.HttpContext.GetLang()}_{SelectOptionsCacheVersion}_{forFilter}";

            if (_cache.TryGetValue(cacheKey, out List<Parameter>? cached) && cached != null) return cached;

            var result = await LoadParameterOptionsAsync(await QueryAsync($"SELECT Id, CategoryId, Name, Type, NameLV, NameRU FROM Parameters WHERE CategoryId IN ({string.Join(",", idList)})", MapPRow), forFilter);

            _cache.Set(cacheKey, result, CacheDuration);
            return result;
        }
        public async Task<List<Parameter>> GetParametersAsync(int categoryId, bool forFilter = false)
        {
            var cacheKey = $"cat_params_single_{categoryId}_{_httpContextAccessor.HttpContext.GetLang()}_{SelectOptionsCacheVersion}_{forFilter}";

            if (_cache.TryGetValue(cacheKey, out List<Parameter>? cached) && cached != null) return cached;

            var result = await LoadParameterOptionsAsync(await QueryAsync("SELECT Id, CategoryId, Name, Type, NameLV, NameRU FROM Parameters WHERE CategoryId = @CategoryId", MapPRow, p => p.AddWithValue("@CategoryId", categoryId)), forFilter);

            _cache.Set(cacheKey, result, CacheDuration);
            return result;
        }
        private async Task<List<Parameter>> LoadParameterOptionsAsync(List<Param> parameters, bool forFilter)
        {
            if (parameters == null || parameters.Count == 0) return new List<Parameter>();

            var lang = _httpContextAccessor.HttpContext.GetLang();

            var resultDict = parameters.ToDictionary(p => p.Id, p => new Parameter { Param = p });

            (string InClause, Action<SqlParameterCollection> AddParams) PrepareInClause(List<int> ids)
            {
                var paramNames = ids.Select((_, i) => $"@id{i}").ToList();
                var inClause = string.Join(",", paramNames);

                Action<SqlParameterCollection> addParams = pr =>
                {
                    for (int i = 0; i < ids.Count; i++) pr.AddWithValue($"@id{i}", ids[i]);
                };

                return (inClause, addParams);
            }

            var selectIds = parameters.Where(p => p.Type == 2 || p.Type == 4 || p.Type == 8).Select(p => p.Id).ToList();
            if (selectIds.Count > 0)
            {
                var (inClause, addParams) = PrepareInClause(selectIds);

                var filterClause = forFilter ? "" : "AND FilterOnly = 0";
                var options = await QueryAsync($"SELECT ParamId, Id, Value, ValueLV, ValueRU FROM SelectOptions WHERE ParamId IN ({inClause}) AND IsConf = 1 {filterClause}", r => new
                    {
                        ParamId = r.GetInt32(0),
                        Option = new SelectOption
                        {
                            Id = r.GetInt32(1),
                            Text = Resolve(lang, r.GetString(2), r.GetStringOrNull(3), r.GetStringOrNull(4))
                        }
                    },
                    addParams);

                foreach (var item in options) if (resultDict.TryGetValue(item.ParamId, out var param)) param.Options.Add(item.Option);
            }

            var rangeIds = parameters.Where(p => p.Type == 5).Select(p => p.Id).ToList();
            if (rangeIds.Count > 0)
            {
                var (inClause, addParams) = PrepareInClause(rangeIds);

                var ranges = await QueryAsync($"SELECT ParamId, MinValue, MaxValue, Step FROM ParameterRange WHERE ParamId IN ({inClause})",
                    r => new
                    {
                        ParamId = r.GetInt32(0),
                        Min = r.GetDecimalOrNull(1),
                        Max = r.GetDecimalOrNull(2),
                        Step = r.GetDecimalOrNull(3)
                    },
                    addParams);

                foreach (var range in ranges)
                    if (resultDict.TryGetValue(range.ParamId, out var param))
                    {
                        param.Min = range.Min;
                        param.Max = range.Max;
                        param.Step = range.Step;
                    }
            }

            var colorIds = parameters.Where(p => p.Type == 6).Select(p => p.Id).ToList();
            if (colorIds.Count > 0)
            {
                var (inClause, addParams) = PrepareInClause(colorIds);

                var colors = await QueryAsync(
                    $"SELECT ParamId, Id, Name, NameLV, NameRU, HexValue, IsMain FROM ColorOptions WHERE ParamId IN ({inClause}) AND IsConf = 1 ORDER BY IsMain DESC",
                    r => new
                    {
                        ParamId = r.GetInt32(0),
                        Option = new ColorOption
                        {
                            Id = r.GetInt32(1),
                            Name = Resolve(lang, r.GetString(2), r.GetStringOrNull(3), r.GetStringOrNull(4)),
                            HexValue = r.GetString(5),
                            IsMain = r.GetBoolean(6),
                        }
                    },
                    addParams);

                foreach (var item in colors) if (resultDict.TryGetValue(item.ParamId, out var param)) param.ColorOptions.Add(item.Option);
            }

            return resultDict.Values.ToList();
        }
        public async Task RebuildClosureAsync()
        {
            await ExecuteAsync("DELETE FROM CategoryClosure");
            await ExecuteAsync(@";WITH CatTree AS (
                                    SELECT Id AS AncestorId, Id AS DescendantId, 0 AS Depth FROM Category
                                    UNION ALL
                                    SELECT ct.AncestorId, c.Id, ct.Depth + 1
                                    FROM Category c
                                    JOIN CatTree ct ON c.ParentId = ct.DescendantId
                                )
                                INSERT INTO CategoryClosure (AncestorId, DescendantId, Depth)
                                SELECT AncestorId, DescendantId, Depth FROM CatTree");
        }
        private void InvalidateAll()
        {
            if (_cache is MemoryCache mc) mc.Compact(1.0);
        }
    }
}