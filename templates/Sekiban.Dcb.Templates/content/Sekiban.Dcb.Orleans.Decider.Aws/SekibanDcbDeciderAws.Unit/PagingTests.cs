using NUnit.Framework;
using SekibanDcbDeciderAws.ApiService.Views;

namespace SekibanDcbDeciderAws.Unit;

public class PagingTests
{
    [TestCase(null, null, 100, 0L)]
    [TestCase(3, 20, 20, 40L)]
    [TestCase(0, 0, 1, 0L)]
    [TestCase(-5, -1, 1, 0L)]
    [TestCase(int.MaxValue, int.MaxValue, 1000, 2147483646000L)]
    public void LimitAndOffset_StayInRange(int? pageNumber, int? pageSize, int limit, long offset) =>
        Assert.That(Paging.From(pageNumber, pageSize), Is.EqualTo(new Paging(limit, offset)));
}
