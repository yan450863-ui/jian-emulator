using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AiAndroid.Core;

public sealed record UiElement(string Ref, string? Parent, string Role, string Text, string ResourceId,
    string Description, int[] Bounds, bool Visible, bool Enabled, bool Clickable, bool Scrollable,
    bool Selected, bool? Checked, bool Focused)
{
    public bool Matches(string text, string resourceId, string description) =>
        (text.Length == 0 || Text == text) && (resourceId.Length == 0 || ResourceId == resourceId)
        && (description.Length == 0 || Description == description);
}

public static class ElementTree
{
    public static List<UiElement> Parse(string raw, bool harmony, string session)
    {
        var nodes = new List<UiElement>();
        string prefix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session + "|" + raw)))[..16];
        string Add(string? parent, Func<string,string?> get, ref bool visible, bool enabled)
        {
            string Value(params string[] keys) => keys.Select(get).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "";
            bool Flag(string key, bool fallback = false) => bool.TryParse(get(key), out var b) ? b : fallback;
            var m = Regex.Match(Value("bounds"), @"^\s*\[\s*(\d+)\s*,\s*(\d+)\s*\]\s*\[\s*(\d+)\s*,\s*(\d+)\s*\]\s*$");
            int[] box = m.Success ? m.Groups.Cast<Group>().Skip(1).Select(g => int.TryParse(g.Value, out int v) ? v : -1).ToArray() : [];
            bool valid = box.Length == 4 && box.All(n => n is >= 0 and <= 4096) && box[2] > box[0] && box[3] > box[1];
            string id = prefix + "-" + nodes.Count;
            visible &= Flag("visible", true) && Flag("visible-to-user", true);
            nodes.Add(new(id, parent, Value("class", "type"), Flag("password") ? "" : Value("text"),
                Value("resource-id", "key", "id"), Value("content-desc", "description", "accessibilityText"), box,
                visible && valid, enabled && Flag("enabled", true),
                Flag("clickable"), Flag("scrollable"), Flag("selected"), Flag("checkable") ? Flag("checked") : null, Flag("focused")));
            return id;
        }
        void Visit(object? item, string? parent = null, bool visible = true, bool enabled = true, int depth = 0)
        {
            if (depth > 128 || nodes.Count >= 20000) throw new AppFault("TREE_TOO_LARGE", "控件树超出解析限制。");
            if (item is JsonArray array) {
                foreach (var child in array) Visit(child, parent, visible, enabled, depth + 1);
                return;
            }
            string? id = parent;
            IEnumerable<object?> children;
            if (item is XElement xml) {
                if (xml.Name.LocalName == "node") id = Add(parent, k => (string?)xml.Attribute(k), ref visible, enabled);
                children = xml.Elements();
            } else if (item is JsonObject json) {
                var attrs = json["attributes"] as JsonObject ?? json;
                if (attrs.ContainsKey("bounds") || attrs.ContainsKey("type")) id = Add(parent, k => attrs[k]?.ToString(), ref visible, enabled);
                children = json["children"] as JsonArray ?? new JsonArray();
            } else return;
            if (id != parent) enabled = nodes[^1].Enabled;
            foreach (var child in children) Visit(child, id, visible, enabled, depth + 1);
        }
        try { Visit(harmony ? JsonNode.Parse(raw, documentOptions: new() { MaxDepth = 300 }) : XDocument.Parse(raw).Root); }
        catch (Exception e) when (e is JsonException or System.Xml.XmlException) { throw new AppFault("TREE_UNAVAILABLE", "无法解析控件树，请重新观察。"); }
        if (nodes.Count == 0) throw new AppFault("TREE_UNAVAILABLE", "页面未提供控件，请查看截图。");
        return nodes;
    }

    public static UiElement Resolve(List<UiElement> nodes, string reference, string text, string resourceId, string description)
    {
        var hits = nodes.Where(n => (reference == "" || n.Ref == reference) && n.Matches(text, resourceId, description)).ToArray();
        if (hits.Length == 0 && reference != "") throw new AppFault("STALE_ELEMENT", "页面或条件已变，请重新调用 elements。");
        if (hits.Length != 1) throw new AppFault("SELECTOR_AMBIGUOUS", $"匹配 {hits.Length} 项，请用 elements 核对并指定 elementRef。");
        if (!hits[0].Visible || !hits[0].Enabled) throw new AppFault("ELEMENT_NOT_AVAILABLE", "目标不可见或已禁用。");
        return hits[0];
    }
}

public sealed partial class DeviceManager
{
    private async Task<List<UiElement>> ReadElementsAsync(Device d) =>
        ElementTree.Parse(await TreeLockedAsync(d), d.IsHarmony, $"{d.Id}/{d.ProcessStartedAt:O}");

    private async Task<object> ElementsAsync(Device d, JsonObject args, bool ai)
    {
        string text = Text(args, "text"), resourceId = Text(args, "resourceId"), description = Text(args, "description");
        int offset = Math.Max(0, Number(args, "offset", 0)), limit = Math.Clamp(Number(args, "limit", 40), 1, 100);
        int wait = Math.Clamp(Number(args, "waitMs", 0), 0, 15000);
        bool full = args["full"]?.GetValue<bool>() ?? false;
        return await UseAsync<object>(d, ai, async () => {
            var clock = Stopwatch.StartNew();
            while (true) {
                var rows = await ReadElementsAsync(d);
                var matches = rows.Where(n => (full || n.Visible && (n.Clickable || n.Scrollable || n.Focused || n.Checked.HasValue ||
                    n.Text.Length + n.Description.Length + n.ResourceId.Length > 0)) && n.Matches(text, resourceId, description)).ToArray();
                if (matches.Length > 0 || clock.ElapsedMilliseconds >= wait) {
                    var elements = matches.Skip(offset).Take(limit).ToArray();
                    return new { instanceId = d.Id, total = matches.Length, offset, nextOffset = offset + elements.Length < matches.Length ? (int?)(offset + elements.Length) : null,
                        timedOut = wait > 0 && matches.Length == 0, elements };
                }
                await Task.Delay(Math.Clamp(wait - (int)clock.ElapsedMilliseconds, 1, 400), d.ActiveToken);
            }
        });
    }
}
