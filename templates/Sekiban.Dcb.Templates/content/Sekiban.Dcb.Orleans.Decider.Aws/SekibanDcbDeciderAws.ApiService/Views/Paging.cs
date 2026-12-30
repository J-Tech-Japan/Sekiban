namespace SekibanDcbDeciderAws.ApiService.Views;

public readonly record struct Paging(int Limit, int Offset)
{
    public const int DefaultPageSize = 100;

    public static Paging From(int? pageNumber, int? pageSize)
    {
        var size = pageSize ?? DefaultPageSize;
        return new Paging(size, ((pageNumber ?? 1) - 1) * size);
    }
}
