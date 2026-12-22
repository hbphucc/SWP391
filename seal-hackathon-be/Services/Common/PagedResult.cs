using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace SEAL.NET.Services.Common
{
    /// <summary>Paging parameters shared by every list that keeps growing.</summary>
    public class PageRequest
    {
        [Range(1, 100_000)]
        public int Page { get; set; } = 1;

        [Range(1, 200)]
        public int PageSize { get; set; } = 20;
    }

    public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

    public static class PagingExtensions
    {
        /// <summary>
        /// Order the query by something unique first. Rows that tie can otherwise show up
        /// on two pages, or on none.
        /// </summary>
        public static async Task<PagedResult<T>> ToPageAsync<T>(this IQueryable<T> query, PageRequest request)
        {
            var total = await query.CountAsync();
            var items = await query
                .Skip((request.Page - 1) * request.PageSize)
                .Take(request.PageSize)
                .ToListAsync();

            return new PagedResult<T>(items, request.Page, request.PageSize, total);
        }
    }
}
