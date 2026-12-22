using System.Net.Http;
using System.Text.Json.Nodes;

namespace OmniTether;

/// <summary>Есть ли на GitHub выпуск новее. О компьютере ничего не сообщает.</summary>
public static class UpdateCheck
{
    public const string PageUrl = "https://github.com/lredi1337/OmniTether/releases/latest";
    const string ApiUrl = "https://api.github.com/repos/lredi1337/OmniTether/releases/latest";

    public static async Task<Version> LatestAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OmniTether"); // без него GitHub не отвечает
        var o = JsonNode.Parse(await http.GetStringAsync(ApiUrl));
        return ParseTag((string?)o?["tag_name"]) ?? throw new FormatException("непонятный номер версии");
    }

    /// <summary>«v0.4.0» → 0.4.0.</summary>
    public static Version? ParseTag(string? tag) => Version.TryParse(tag?.TrimStart('v'), out var v) ? v : null;

    /// <summary>Сравнивает три первых числа: у сборки их четыре, у тега три.</summary>
    public static bool IsNewer(Version latest, Version? current) =>
        current == null || Norm(latest) > Norm(current);

    static Version Norm(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
}
