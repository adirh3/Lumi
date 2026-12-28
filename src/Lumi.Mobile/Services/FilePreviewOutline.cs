using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Lumi.Mobile.Services;

public sealed record FileOutlineItem(string Label, List<FileOutlineItem>? Children = null);

/// <summary>A bounded, read-only outline. Archive names are labels, never paths to extract.</summary>
internal sealed class FilePreviewOutline
{
    private const int MaxItems = 512;
    private const int MaxDepth = 24;
    private int _remaining = MaxItems;

    internal List<FileOutlineItem> Items { get; } = [];
    internal bool IsLimited { get; private set; }

    internal static FilePreviewOutline ReadArchive(string path, CancellationToken token)
    {
        var outline = new FilePreviewOutline();
        using var archive = ZipFile.OpenRead(path);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var folder = outline.Items;
            var segments = entry.FullName.Replace('\\', '/').Split('/', MaxDepth, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < segments.Length; i++)
            {
                if (!outline.Take(i))
                    return outline;
                if (i == segments.Length - 1 && entry.Name.Length > 0)
                {
                    folder.Add(new FileOutlineItem($"{segments[i]}  ·  {FilePreviewContent.FormatSize(entry.Length)}"));
                    break;
                }
                var subfolder = folder.Find(item => item.Children is not null && item.Label == segments[i]);
                if (subfolder is null)
                    folder.Add(subfolder = new FileOutlineItem(segments[i], []));
                else
                    outline._remaining++;
                folder = subfolder.Children!;
            }
        }
        return outline;
    }

    internal static FilePreviewOutline Parse(string format, string text)
    {
        var outline = new FilePreviewOutline();
        if (format == "json")
        {
            using var json = JsonDocument.Parse(text);
            outline.AddJson(outline.Items, "$", json.RootElement, 0);
        }
        else
        {
            using var reader = XmlReader.Create(new StringReader(text),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            outline.AddXml(outline.Items, XElement.Load(reader), 0);
        }
        return outline;
    }

    private bool Take(int depth)
    {
        if (depth <= MaxDepth && _remaining-- > 0)
            return true;
        IsLimited = true;
        return false;
    }

    private void AddJson(List<FileOutlineItem> parent, string name, JsonElement value, int depth)
    {
        if (!Take(depth))
            return;
        if (value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
        {
            parent.Add(new FileOutlineItem($"{name}: {value.GetRawText()}"));
            return;
        }
        List<FileOutlineItem> children = [];
        parent.Add(new FileOutlineItem(value.ValueKind == JsonValueKind.Array ? $"{name} [{value.GetArrayLength()}]" : name, children));
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (IsLimited) break;
                AddJson(children, property.Name, property.Value, depth + 1);
            }
        }
        else
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (IsLimited) break;
                AddJson(children, $"[{index++}]", item, depth + 1);
            }
        }
    }

    private void AddXml(List<FileOutlineItem> parent, XElement element, int depth)
    {
        if (!Take(depth))
            return;
        var attributes = string.Join(" ", element.Attributes());
        var label = $"<{element.Name.LocalName}{(attributes.Length > 0 ? " " + attributes : "")}>";
        if (!element.HasElements)
        {
            parent.Add(new FileOutlineItem($"{label} {element.Value}"));
            return;
        }
        List<FileOutlineItem> children = [];
        parent.Add(new FileOutlineItem(label, children));
        foreach (var child in element.Elements())
        {
            if (IsLimited) break;
            AddXml(children, child, depth + 1);
        }
    }
}
