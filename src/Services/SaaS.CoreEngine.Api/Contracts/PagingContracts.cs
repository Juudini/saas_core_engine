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

    /// <summary>
    /// Capped rather than unbounded: page numbers only have to reach the end of
    /// a real table, and (Page - 1) * PageSize on an int.MaxValue page overflows
    /// to a NEGATIVE offset, which Postgres rejects with a 500 - reachable with
    /// a query string alone.
    /// </summary>
    public const int MaxPage = 1_000_000;

    [Range(1, MaxPage)]
    public int Page { get; init; } = 1;

    [Range(1, MaxPageSize)]
    public int PageSize { get; init; } = 50;

    internal int Take => Math.Clamp(PageSize, 1, MaxPageSize);

    // Clamped, not just validated: model-binding failures are not fatal by
    // default for every host configuration, so the arithmetic itself must be
    // safe regardless of what reached it.
    internal int Skip => (Math.Clamp(Page, 1, MaxPage) - 1) * Take;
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
