namespace MangaHub.Core.Services;

public enum CatalogMediaFormat
{
    Unspecified, Manga, Manhwa, Manhua, Webtoon, LightNovel, Novel, OneShot, Doujinshi, Other, Imported
}

public static class CatalogMediaFormats
{
    public static CatalogMediaFormat Parse(string? value) => value?.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_') switch
    {
        null or "" or "unknown" or "unspecified" => CatalogMediaFormat.Unspecified,
        "manga" => CatalogMediaFormat.Manga,
        "manhwa" or "korean_manhwa" => CatalogMediaFormat.Manhwa,
        "manhua" => CatalogMediaFormat.Manhua,
        "webtoon" or "webtoons" => CatalogMediaFormat.Webtoon,
        "light_novel" => CatalogMediaFormat.LightNovel,
        "novel" => CatalogMediaFormat.Novel,
        "one_shot" or "oneshot" => CatalogMediaFormat.OneShot,
        "doujinshi" or "doujin" => CatalogMediaFormat.Doujinshi,
        "other" => CatalogMediaFormat.Other,
        _ => CatalogMediaFormat.Imported
    };

    public static string ToCode(CatalogMediaFormat value) => value switch
    {
        CatalogMediaFormat.Unspecified => "",
        CatalogMediaFormat.LightNovel => "light_novel",
        CatalogMediaFormat.OneShot => "one_shot",
        _ => value.ToString().ToLowerInvariant()
    };

    public static string Normalize(string value) =>
        Parse(value) is CatalogMediaFormat.Imported ? value.Trim() : ToCode(Parse(value));
}
