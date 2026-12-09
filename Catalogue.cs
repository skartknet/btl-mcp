using System.ComponentModel;
using System.Net;
using HtmlAgilityPack;
using ModelContextProtocol.Server;

namespace BtlMcp;

public record Item(int Id, string Name, string Code, string Location, int Quantity, string Url, string? Image, List<string> Categories);

public class Catalogue(HttpClient http)
{
    const string Browse = "/library/inventory/browse";
    static readonly TimeSpan Ttl = TimeSpan.FromHours(6); // ponytail: fixed TTL, add manual refresh if staleness matters
    readonly SemaphoreSlim gate = new(1, 1);
    List<Item> items = [];
    DateTime loaded = DateTime.MinValue;

    public async Task<List<Item>> GetAll(CancellationToken ct)
    {
        if (DateTime.UtcNow - loaded < Ttl) return items;
        await gate.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow - loaded < Ttl) return items;
            var byId = new Dictionary<int, Item>();
            foreach (var item in await Crawl("", ct)) byId[item.Id] = item;
            foreach (var cat in await Categories(ct))
                foreach (var item in await Crawl($"&category_hierarchy={Uri.EscapeDataString(cat.Path)}", ct))
                    foreach (var match in byId.Values.Where(i => i.Name == item.Name)) // stack representatives differ per filter, so match on name
                        if (!match.Categories.Contains(cat.Name)) match.Categories.Add(cat.Name);
            items = [.. byId.Values];
            loaded = DateTime.UtcNow;
            return items;
        }
        finally { gate.Release(); }
    }

    async Task<HtmlDocument> Load(string url, CancellationToken ct)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(await http.GetStringAsync(url, ct));
        return doc;
    }

    async Task<List<(string Name, string Path)>> Categories(CancellationToken ct)
    {
        // Regex, not HtmlAgilityPack: HAP drops these links (they sit inside a form).
        var html = await http.GetStringAsync(Browse, ct);
        return System.Text.RegularExpressions.Regex.Matches(html, "category_hierarchy=(0%2F[^\"&]+)")
            .Select(m => Uri.UnescapeDataString(m.Groups[1].Value.Replace('+', ' ')))
            .Distinct()
            .Select(p => (Name: p.Split('/')[1].Split('|')[0], Path: p))
            .ToList();
    }

    async Task<List<Item>> Crawl(string extra, CancellationToken ct)
    {
        var all = new List<Item>();
        for (var offset = 0; ; offset += 15)
        {
            var doc = await Load($"{Browse}?offset={offset}&max=15{extra}", ct);
            var cards = doc.DocumentNode.SelectNodes("//div[contains(@class,'thumbnail') and contains(@class,'result')]");
            if (cards is null) break;
            all.AddRange(cards.Select(Parse).OfType<Item>());
            if (cards.Count < 15) break;
            await Task.Delay(100, ct); // be polite to a volunteer-run site
        }
        return all;
    }

    static Item? Parse(HtmlNode card)
    {
        var a = card.SelectSingleNode(".//div[contains(@class,'result-title')]/a");
        if (a is null) return null;
        var title = WebUtility.HtmlDecode(a.InnerText).Trim();
        var code = "";
        var open = title.LastIndexOf(" (");
        if (open > 0 && title.EndsWith(')')) { code = title[(open + 2)..^1]; title = title[..open]; }
        var href = a.GetAttributeValue("href", "");
        var qty = int.TryParse(card.SelectSingleNode(".//span[contains(@class,'stack-count')]")?.InnerText, out var q) ? q : 1;
        return new Item(
            int.Parse(href[(href.LastIndexOf('/') + 1)..]), title, code,
            WebUtility.HtmlDecode(card.SelectSingleNode(".//div[contains(@class,'result-location')]")?.InnerText ?? "").Trim(),
            qty, "https://brunswicktoollibrary.myturn.com" + href,
            card.SelectSingleNode(".//img")?.GetAttributeValue("src", null), []);
    }

    public async Task<object> Detail(int id, CancellationToken ct)
    {
        var doc = await Load($"/library/inventory/show/{id}", ct);
        var n = doc.DocumentNode;
        string T(string xp) => WebUtility.HtmlDecode(n.SelectSingleNode(xp)?.InnerText ?? "").Replace(" ", " ").Trim();
        var fields = new Dictionary<string, string>();
        foreach (var r in n.SelectNodes("(//div[contains(@class,'sidebar')]//table)[1]//tr") ?? new HtmlNodeCollection(null))
        {
            var c = r.SelectNodes("td");
            if (c?.Count == 2) fields[c[0].InnerText.Trim()] = WebUtility.HtmlDecode(c[1].InnerText).Trim();
        }
        return new
        {
            id,
            name = T("//h1/text()[normalize-space()]"),
            category = n.SelectNodes("//ul[contains(@class,'breadcrumb')]//li[position()>1]/a")?.Select(a => WebUtility.HtmlDecode(a.InnerText).Trim()).ToList(),
            fields,
            description = T("//div[contains(@class,'item-description')]"),
            url = $"https://brunswicktoollibrary.myturn.com/library/inventory/show/{id}",
        };
    }

    // Every query word must hit name, category, code or location; name hits score highest.
    public static IEnumerable<Item> Search(IEnumerable<Item> src, string query, string? category)
    {
        var words = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return src
            .Where(i => category is null || i.Categories.Any(c => c.Contains(category, StringComparison.OrdinalIgnoreCase)))
            .Select(i => (i, scores: words.Select(w => Score(i, w)).ToList()))
            .Where(x => x.scores.All(s => s > 0))
            .OrderByDescending(x => x.scores.Sum()).ThenBy(x => x.i.Name)
            .Select(x => x.i);

        static int Score(Item i, string w) =>
            (i.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ? 10 : 0) +
            (i.Categories.Any(c => c.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 3 : 0) +
            (i.Location.Contains(w, StringComparison.OrdinalIgnoreCase) || i.Code == w ? 1 : 0);
    }
}

[McpServerToolType]
public class Tools(Catalogue cat)
{
    [McpServerTool(Name = "search_tools", Title = "Search tools", ReadOnly = true, Destructive = false, OpenWorld = true), Description("Search the Brunswick Tool Library catalogue by keyword (e.g. 'drill', 'ladder'). Returns matching tools with quantity, shelf location and link.")]
    public async Task<object> Search(
        [Description("Keywords; all must match name, category or location")] string query,
        [Description("Optional category filter, e.g. 'Power Tools', 'Garden Tools'")] string? category = null,
        [Description("Max results (default 20)")] int limit = 20,
        CancellationToken ct = default)
    {
        var hits = Catalogue.Search(await cat.GetAll(ct), query, category).ToList();
        return new { total = hits.Count, items = hits.Take(Math.Clamp(limit, 1, 100)) };
    }

    [McpServerTool(Name = "list_categories", Title = "List categories", ReadOnly = true, Destructive = false, OpenWorld = true), Description("List catalogue categories with item counts.")]
    public async Task<object> ListCategories(CancellationToken ct = default) =>
        (await cat.GetAll(ct)).SelectMany(i => i.Categories).GroupBy(c => c).Select(g => new { category = g.Key, count = g.Count() }).OrderBy(x => x.category);

    [McpServerTool(Name = "get_item", Title = "Get tool details", ReadOnly = true, Destructive = false, OpenWorld = true), Description("Full details for one tool (manufacturer, model, description, manuals). Use an id from search_tools.")]
    public Task<object> GetItem([Description("Item id")] int id, CancellationToken ct = default) => cat.Detail(id, ct);
}
