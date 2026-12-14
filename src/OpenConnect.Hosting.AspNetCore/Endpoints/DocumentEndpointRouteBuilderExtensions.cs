using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using OpenConnect.Hosting.AspNetCore.Endpoints;

namespace OpenConnect.Hosting.AspNetCore;

/// <summary>Endpoint route builder extensions for the durable tenant-facing document service (<c>/openconnect/v1/documents</c>).</summary>
public static class DocumentEndpointRouteBuilderExtensions
{
    /// <summary>Maps authenticated <c>/openconnect/v1/documents</c> upload, job, result, content, and delete endpoints.</summary>
    public static IEndpointRouteBuilder MapOpenConnectDocuments(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup("/openconnect/v1/documents").RequireAuthorization();

        group.MapPost("", DocumentEndpoints.UploadDocumentAsync);
        group.MapPost("/{id}/jobs", DocumentEndpoints.SubmitJobAsync);
        group.MapGet("/{id}/jobs/{jobId}", DocumentEndpoints.GetJobAsync);
        group.MapPost("/{id}/jobs/{jobId}/cancel", DocumentEndpoints.CancelJobAsync);
        group.MapGet("/{id}/results/{resultId}", DocumentEndpoints.GetResultAsync);
        group.MapGet("/{id}/content", DocumentEndpoints.DownloadContentAsync);
        group.MapDelete("/{id}", DocumentEndpoints.DeleteDocumentAsync);

        return endpoints;
    }
}
