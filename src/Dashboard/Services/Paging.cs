namespace Dashboard.Services;

internal static class Paging
{
    /// <summary>Index of the first row on a page, held to the last page when the list has shrunk.</summary>
    public static int StartOf(int page, int pageSize, int total) =>
        Math.Min(page * pageSize, Math.Max(0, (total - 1) / pageSize * pageSize));
}
