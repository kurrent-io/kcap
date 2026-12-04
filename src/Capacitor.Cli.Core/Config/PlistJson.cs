using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Capacitor.Cli.Core.Config;

/// <summary>
/// An XML property list as JSON. A <c>date</c> or <c>data</c> value has no JSON form and is left out
/// rather than failing the whole list: management agents write such keys beside the real ones, and
/// refusing the list would leave the machine unmanaged.
/// </summary>
public static class PlistJson {
    /// <summary>The top-level dictionary, or null when <paramref name="xml"/> is not a plist holding one.</summary>
    public static JsonObject? FromXml(string xml) {
        XDocument doc;
        try {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            doc = XDocument.Load(reader);
        } catch (XmlException) {
            return null;
        }

        return doc.Root is { Name.LocalName: "plist" } root && root.Elements().FirstOrDefault() is { Name.LocalName: "dict" } dict
            ? Dict(dict)
            : null;
    }

    static JsonObject Dict(XElement dict) {
        var obj = new JsonObject();
        string? key = null;

        foreach (var element in dict.Elements()) {
            if (element.Name.LocalName == "key") {
                key = element.Value;
                continue;
            }

            if (key is null) continue;

            if (Value(element, out var value)) obj[key] = value;
            key = null;
        }

        return obj;
    }

    static bool Value(XElement element, out JsonNode? value) {
        value = null;
        switch (element.Name.LocalName) {
            case "dict":
                value = Dict(element);
                return true;
            case "array":
                var array = new JsonArray();
                foreach (var item in element.Elements())
                    if (Value(item, out var v)) array.Add(v);
                value = array;
                return true;
            case "string":
                value = JsonValue.Create(element.Value);
                return true;
            case "integer" when long.TryParse(element.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i):
                value = JsonValue.Create(i);
                return true;
            case "real" when double.TryParse(element.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d):
                value = JsonValue.Create(d);
                return true;
            case "true":
                value = JsonValue.Create(true);
                return true;
            case "false":
                value = JsonValue.Create(false);
                return true;
            default:
                return false;
        }
    }
}
