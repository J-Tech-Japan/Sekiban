using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using DcbOrleans.WithoutResult.ApiService.Exceptions;

namespace SekibanDcbOrleansAws.Unit;

public class MalformedRequestTests
{
    [TestCase(400)]
    [TestCase(413)]
    public async Task InvalidBody_PreservesClientErrorStatus(int status)
    {
        var context = new DefaultHttpContext
        { RequestServices = new ServiceCollection().BuildServiceProvider(), Response = { Body = new MemoryStream() } };
        await new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance)
            .TryHandleAsync(context, new BadHttpRequestException("Malformed JSON", status), default);
        Assert.That(context.Response.StatusCode, Is.EqualTo(status));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TagConflict_Returns409(bool storeConflict)
    {
        Exception conflict = storeConflict
            ? new Sekiban.Dcb.Storage.ExpectedTagPositionConflictException([])
            : new InvalidOperationException("Failed to reserve tags: room");
        var context = new DefaultHttpContext
        { RequestServices = new ServiceCollection().BuildServiceProvider(), Response = { Body = new MemoryStream() } };
        await new GlobalExceptionHandler(NullLogger<GlobalExceptionHandler>.Instance)
            .TryHandleAsync(context, conflict, default);
        Assert.That(context.Response.StatusCode, Is.EqualTo(409));
    }
}
