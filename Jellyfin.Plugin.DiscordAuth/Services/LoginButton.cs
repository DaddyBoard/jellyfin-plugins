using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.DiscordAuth.Services;

internal sealed class LoginButton : IStartupFilter
{
    private const string Tag = "<script defer src=\"../DiscordAuth/LoginScript\"></script>";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InjectAsync);
        next(app);
    };

    private static async Task InjectAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        var path = request.Path.Value ?? string.Empty;
        if (!HttpMethods.IsGet(request.Method) ||
            (!path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase) &&
             !path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)))
        {
            await next(context);
            return;
        }

        request.Headers.Remove("Accept-Encoding");
        request.Headers.Remove("If-None-Match");
        request.Headers.Remove("If-Modified-Since");
        var response = context.Response;
        var original = response.Body;
        using var buffer = new MemoryStream();
        response.Body = buffer;
        try
        {
            await next(context);
        }
        finally
        {
            response.Body = original;
        }

        if (response.StatusCode == StatusCodes.Status200OK &&
            response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true &&
            !response.Headers.ContainsKey("Content-Encoding") && !response.HasStarted)
        {
            var html = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (end >= 0 && !html.Contains(Tag, StringComparison.Ordinal))
            {
                var bytes = Encoding.UTF8.GetBytes(html.Insert(end, Tag));
                response.Headers.Remove("ETag");
                response.Headers.Remove("Last-Modified");
                response.Headers.CacheControl = "no-cache";
                response.ContentLength = bytes.Length;
                await original.WriteAsync(bytes, context.RequestAborted);
                return;
            }
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(original, context.RequestAborted);
    }
}
