using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace LoginBackend.controller;

public sealed class ActivityUploadLimits
{
    public const string Section = "ActivityUpload";
    public int MaxPoints { get; set; } = 100_000;
    public long MaxRequestBytes { get; set; } = 16 * 1024 * 1024;
}

public sealed class ActivityUploadSizeFilter(IOptions<ActivityUploadLimits> limits) : IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var feature = context.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
            feature.MaxRequestBodySize = limits.Value.MaxRequestBytes;
    }

    public void OnResourceExecuted(ResourceExecutedContext context) { }
}
