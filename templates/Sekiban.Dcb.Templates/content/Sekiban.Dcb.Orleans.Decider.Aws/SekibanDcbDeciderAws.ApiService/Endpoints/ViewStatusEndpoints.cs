using Sekiban.Dcb.MaterializedView;
using Sekiban.Dcb.MaterializedView.Orleans;

namespace SekibanDcbDeciderAws.ApiService.Endpoints;

public static class ViewStatusEndpoints
{
    public static void MapViewStatusEndpoints(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/views/status", GetStatusAsync)
            .WithTags("Materialized Views")
            .WithName("GetMaterializedViewStatus");

    /// <summary>For each view: its tables, and how far it has been built.</summary>
    private static async Task<IResult> GetStatusAsync(
        IMvOrleansQueryAccessor accessor,
        IEnumerable<IMaterializedViewProjector> projectors,
        CancellationToken cancellationToken)
    {
        var views = new List<object>();
        foreach (var projector in projectors)
        {
            var context = await accessor.GetAsync(projector, cancellationToken: cancellationToken);
            views.Add(new
            {
                viewName = projector.ViewName,
                entries = context.Entries,
                status = await context.Grain.GetStatusAsync()
            });
        }

        return Results.Ok(views);
    }
}
