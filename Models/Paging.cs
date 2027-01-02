namespace SafeLearnKids.Web.Models;

// One page of a list: which page, how many pages and rows in all. Every list in the app shows Paging.PageSize rows
// a page and uses Views/Shared/_Pager.cshtml, so paging looks and behaves the same everywhere.
public record PageInfo(int Page, int TotalPages, int Total, int Size)
{
    public int Skip => (Page - 1) * Size;
    // 1-based numbers of the first and last row on this page ("Hiển thị 11–20 / 57"); 0 when the list is empty.
    public int From => Total == 0 ? 0 : Skip + 1;
    public int To => Math.Min(Total, Skip + Size);
}

public static class Paging
{
    public const int PageSize = 10;

    // A page number out of range (0, negative, past the end, typed by hand) lands on the nearest real page.
    public static PageInfo Of(int total, int page, int size = PageSize)
    {
        if (size <= 0) size = PageSize;
        var pages = Math.Max(1, (int)Math.Ceiling(total / (double)size));
        return new PageInfo(Math.Clamp(page, 1, pages), pages, total, size);
    }

    public static IQueryable<T> Page<T>(this IQueryable<T> query, PageInfo page) => query.Skip(page.Skip).Take(page.Size);

    public static IEnumerable<T> Page<T>(this IEnumerable<T> items, PageInfo page) => items.Skip(page.Skip).Take(page.Size);
}

// What _Pager needs: the page, the query-string name of its page number (a page with two lists uses two names)
// and an optional #anchor so the browser returns to that list.
public record PagerModel(PageInfo Info, string Param = "page", string? Anchor = null, string Label = "Phân trang");
