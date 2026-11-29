using Microsoft.AspNetCore.Mvc;

namespace Shittim_Server.Controllers;

// Lobby & Gacha banner art for Management_BannerList. Nothing in the pipeline serves files - the app is MapControllers plus /health - so the image needs a route.
// Catch-all handles both Url-only fetches (e.g. /banner/gacha_recruit_90050754/) and Url + localized FileName concatenations
// (e.g. /banner/gacha_recruit_90050754/gacha_recruit_90050754_Tw.png or /banner/Event_Banner_854_En.png).
[ApiController]
public class BannerController : ControllerBase
{
    [HttpGet("/banner/{**path}")]
    public IResult Image(string? path)
    {
        var bannerDir = Path.Combine(AppContext.BaseDirectory, "Data", "Banner");
        var resolved = ResolveBannerFile(bannerDir, path);

        if (resolved == null)
        {
            var fallback = Path.Combine(AppContext.BaseDirectory, "Data", "Koyuki", "koyuki.png");
            if (!System.IO.File.Exists(fallback))
                return Results.NotFound();
            resolved = fallback;
        }

        return Results.Bytes(System.IO.File.ReadAllBytes(resolved), "image/png");
    }

    internal static string? ResolveBannerFile(string bannerDir, string? requestPath)
    {
        if (string.IsNullOrWhiteSpace(requestPath) || !Directory.Exists(bannerDir))
            return null;

        var segments = requestPath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Check from the last path segment backwards (file name first, then parent directory name for Url-only fetches).
        for (var i = segments.Length - 1; i >= 0; i--)
        {
            var rawName = Path.GetFileNameWithoutExtension(segments[i]);
            if (string.IsNullOrWhiteSpace(rawName) || rawName.Contains(".."))
                continue;

            var exact = Path.Combine(bannerDir, rawName + ".png");
            if (System.IO.File.Exists(exact))
                return exact;

            // LocalizeService.GetLocalizeBannerImageName splices a locale suffix (_Tw, _En, _Kr, _Th, _Jp, ...) before .png.
            var cut = rawName.LastIndexOf('_');
            if (cut > 0)
            {
                var stripped = Path.Combine(bannerDir, rawName[..cut] + ".png");
                if (System.IO.File.Exists(stripped))
                    return stripped;
            }
        }

        return null;
    }
}
