namespace SekibanDcbDeciderAws.ApiService.Views;

public readonly record struct Paging(int Limit, long Offset)
{
    public const int DefaultPageSize = 100;
    public const int MaxPageSize = 1000;

    public static Paging From(int? pageNumber, int? pageSize)
    {
        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        return new Paging(size, (Math.Max(pageNumber ?? 1, 1) - 1L) * size);
    }
}
