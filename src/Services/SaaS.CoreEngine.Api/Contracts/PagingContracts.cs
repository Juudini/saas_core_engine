using System.ComponentModel.DataAnnotations;

namespace SaaS.CoreEngine.Api.Contracts;

/// <summary>
/// Bounded paging for every collection endpoint. Unbounded list endpoints are a
/// per-tenant availability risk: one tenant with a large table could pull its
/// entire history into memory on a single request.
/// </summary>
public sealed record PageRequest
{
    public const int MaxPageSize = 200;

    [Range(1, int.MaxValue)]
    public int Page { get; init; } = 1;

    [Range(1, MaxPageSize)]
    public int PageSize { get; init; } = 50;

    internal int Take => Math.Clamp(PageSize, 1, MaxPageSize);

    internal int Skip => (Math.Max(Page, 1) - 1) * Take;
}

public sealed record PagedResponse<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => PageSize == 0 ? 0 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

public static class PagedResponse
{
    public static PagedResponse<T> Create<T>(IReadOnlyList<T> items, int totalCount, PageRequest page) =>
        new(items, Math.Max(page.Page, 1), page.Take, totalCount);
}
