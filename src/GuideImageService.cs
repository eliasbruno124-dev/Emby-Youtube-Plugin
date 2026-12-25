using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using System;
using System.IO;

namespace Emby.YouTubePlugin
{
    // Static help pictures from the plugin itself. <img> tags send no access
    // token, so with Emby's default (authenticated) the setup guide showed
    // broken images and logged "Access token is invalid or expired".
    [Unauthenticated]
    [Route("/YouTubePlugin/GuideImage/{Name}", "GET", Summary = "Gets a setup guide image.")]
    public class GetYouTubeGuideImage : IReturn<Stream>
    {
        public string? Name { get; set; }
    }

    public sealed class GuideImageService : IService, IRequiresRequest
    {
        private static readonly string BuildTag =
            typeof(Plugin).Assembly.ManifestModule.ModuleVersionId.ToString("N");

        public IRequest Request { get; set; } = null!;

        public object Get(GetYouTubeGuideImage request)
        {
            var name = Path.GetFileName(request.Name ?? string.Empty);
            if (string.IsNullOrWhiteSpace(name)
                || name.IndexOfAny(new[] { '/', '\\' }) >= 0
                || !name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound();
            }

            var resourceName = $"{typeof(Plugin).Namespace}.Configuration.guide.{name}";
            var stream = typeof(Plugin).Assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                return NotFound();
            }

            // The file names never change, so a long max-age kept old pictures in
            // the browser after a plugin update. no-cache plus an ETag tied to
            // this build makes the browser ask every time and get a cheap 304
            // until a new DLL ships different pictures.
            var etag = "\"" + BuildTag + "-" + name.ToLowerInvariant() + "\"";
            Request.Response.AddHeader("Cache-Control", "no-cache");
            Request.Response.AddHeader("ETag", etag);
            if (string.Equals(Request.Headers["If-None-Match"], etag, StringComparison.Ordinal))
            {
                stream.Dispose();
                SetResponse("image/png", 304);
                return new MemoryStream();
            }

            SetResponse("image/png", 200);
            return stream;
        }

        private object NotFound()
        {
            SetResponse("text/plain", 404);
            return "Guide image not found.";
        }

        private void SetResponse(string contentType, int statusCode)
        {
            Request.ResponseContentType = contentType;
            Request.Response.ContentType = contentType;
            Request.Response.StatusCode = statusCode;
        }
    }
}
